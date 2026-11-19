using Awid.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>
/// N5: global capacity admission. Production (Enforced) refuses every tenant unless ALL limits are configured; isolated testing may leave them unset
/// (with a warning); configured limits are always enforced; and the check-and-reserve is atomic under concurrent starts.
/// There are no default numbers: every limit in these tests is set by the test.
/// </summary>
public sealed class CapacityTests
{
    private static string Tenant(string id) => ContainerManager.ContainerName(id);

    private static void Enforce(RuntimeOptions o, int? tenants = 10, long? memory = 10_000, double? cpu = 10, long? disk = 100_000)
    {
        o.CapacityMode = CapacityMode.Enforced;
        o.Capacity = new CapacityOptions { MaxTenants = tenants, MaxTotalMemoryMb = memory, MaxTotalCpuCores = cpu, MaxTotalDiskMb = disk, MaxImageSizeMb = 100_000, MaxTotalImageStorageMb = 1_000_000 };
    }

    // distinct first 8 hex characters: those name the kernel bridge, and two ids that share them are refused (a different test)
    private static string Id(int n) => n.ToString("x8") + new string((char)48, 24);

    // ---- modes ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Enforced_is_the_default_and_admits_nobody_while_limits_are_missing()
    {
        Assert.Equal(CapacityMode.Enforced, new RuntimeOptions().CapacityMode);
        var rig = new Rig(o => { o.CapacityMode = CapacityMode.Enforced; });

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("not configured", ex.Message);
        Assert.Empty(rig.Docker.Calls);                       // not even a read: nothing may be created
        Assert.Null(rig.Registry.Get(Rig.A));
    }

    [Theory]
    [InlineData("tenants")]
    [InlineData("memory")]
    [InlineData("cpu")]
    [InlineData("disk")]
    public async Task Enforced_refuses_when_any_single_limit_is_missing_and_names_it(string missing)
    {
        var rig = new Rig(o => Enforce(o,
            tenants: missing == "tenants" ? null : 10, memory: missing == "memory" ? null : 10_000,
            cpu: missing == "cpu" ? null : 10, disk: missing == "disk" ? null : 100_000));

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains(missing switch { "tenants" => "MaxTenants", "memory" => "MaxTotalMemoryMb", "cpu" => "MaxTotalCpuCores", _ => "MaxTotalDiskMb" }, ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task A_zero_or_negative_limit_counts_as_not_configured(int value)
    {
        var rig = new Rig(o => Enforce(o, tenants: value));
        await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));
    }

    [Fact]
    public async Task Enforced_with_every_limit_configured_admits()
    {
        var rig = new Rig(o => Enforce(o));
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        Assert.NotNull(rig.Registry.Get(Rig.A));
    }

    [Fact]
    public async Task Testing_mode_admits_with_unset_limits_and_warns_once()
    {
        var rig = new Rig(o => o.CapacityMode = CapacityMode.TestingUnlimited);
        var logger = new CapturingLogger<CapacityManager>();
        var capacity = new CapacityManager(rig.Containers, rig.Locks, Options.Create(rig.Options), logger);

        using (await capacity.AdmitAsync(Rig.Request(Rig.A), new AppliedLimits(256, 0.25, 512, 128), default)) { }
        using (await capacity.AdmitAsync(Rig.Request(Rig.B), new AppliedLimits(256, 0.25, 512, 128), default)) { }

        Assert.Equal(1, logger.Count(LogLevel.Warning));
        Assert.Contains(logger.Entries, e => e.Message.Contains("NOT enforced"));
    }

    [Fact]
    public async Task Testing_mode_still_enforces_the_limits_that_are_set()
    {
        var rig = new Rig(o => { o.CapacityMode = CapacityMode.TestingUnlimited; o.Capacity = new CapacityOptions { MaxTenants = 1 }; });
        await rig.Deployments.StartAsync(Rig.Request(Rig.A, "app-a"), default);

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.B, "app-b"), default));

        Assert.Contains("deployments 2 > 1", ex.Message);
    }

    [Fact]
    public void The_configuration_problem_is_reported_for_start_up_in_Enforced_mode_only()
    {
        Assert.NotNull(new Rig(o => o.CapacityMode = CapacityMode.Enforced).Capacity.ConfigurationProblem());
        Assert.Null(new Rig(o => o.CapacityMode = CapacityMode.TestingUnlimited).Capacity.ConfigurationProblem());
        Assert.Null(new Rig(o => Enforce(o)).Capacity.ConfigurationProblem());
    }

    // ---- each limit ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_number_of_deployments_is_capped()
    {
        var rig = new Rig(o => Enforce(o, tenants: 2));
        await rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1"), default);
        await rig.Deployments.StartAsync(Rig.Request(Id(2), "app-2"), default);

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Id(3), "app-3"), default));

        Assert.Contains("deployments 3 > 2", ex.Message);
        Assert.Null(rig.Registry.Get(Id(3)));
        Assert.DoesNotContain(Tenant(Id(3)), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(Tenant(Id(3)), rig.Docker.Networks.Keys);
    }

    [Fact]
    public async Task The_sum_of_memory_is_capped()
    {
        var rig = new Rig(o => Enforce(o, memory: 500));
        await rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1", b => b.MemoryMb = 256), default);

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Id(2), "app-2", b => b.MemoryMb = 256), default));

        Assert.Contains("memory 512 MB > 500 MB", ex.Message);
        await rig.Deployments.StartAsync(Rig.Request(Id(3), "app-3", b => b.MemoryMb = 244), default);   // exactly the remainder fits
    }

    [Fact]
    public async Task The_sum_of_cpu_is_capped()
    {
        var rig = new Rig(o => Enforce(o, cpu: 0.5));
        await rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1"), default);   // 0.25
        await rig.Deployments.StartAsync(Rig.Request(Id(2), "app-2"), default);   // 0.5: exactly the cap

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Id(3), "app-3"), default));

        Assert.Contains("CPU 0.75 > 0.5", ex.Message);
    }

    [Fact]
    public async Task The_sum_of_disk_is_capped()
    {
        var rig = new Rig(o => Enforce(o, disk: 1000));
        await rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1"), default);   // 512

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Id(2), "app-2"), default));

        Assert.Contains("disk 1024 MB > 1000 MB", ex.Message);
    }

    [Fact]
    public async Task Capacity_counts_the_clamped_limits_not_the_requested_ones()
    {
        var rig = new Rig(o => Enforce(o, memory: 600));   // default maximum per container: 512 MB
        await rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1", b => b.MemoryMb = 1_000_000), default);   // clamped to 512, not 1,000,000

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Id(2), "app-2", b => b.MemoryMb = 256), default));
        Assert.Contains("memory 768 MB > 600 MB", ex.Message);
    }

    [Fact]
    public async Task A_stopped_container_still_reserves_its_limits_until_it_is_deleted()
    {
        var rig = new Rig(o => Enforce(o, tenants: 1));
        await rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1"), default);
        rig.Docker.Containers[Tenant(Id(1))].Running = false;                    // exited, but it could be started again

        await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Id(2), "app-2"), default));

        await rig.Deployments.StopAsync(Id(1), default);                          // deleted: the room is free
        await rig.Deployments.StartAsync(Rig.Request(Id(2), "app-2"), default);
    }

    // ---- atomic admission -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_starts_never_exceed_the_cap()
    {
        const int cap = 3;
        for (var round = 0; round < 5; round++)
        {
            var rig = new Rig(o => Enforce(o, tenants: cap));
            rig.Docker.Latency = TimeSpan.FromMilliseconds(15);   // every Docker call lands later than it took effect: the interleaving of a real daemon

            var results = await Task.WhenAll(Enumerable.Range(1, 12).Select(async i =>
            {
                try { await rig.Deployments.StartAsync(Rig.Request(Id(i), $"app-{i}"), default); return (Exception?)null; }
                catch (Exception ex) { return ex; }
            }));

            Assert.Equal(cap, results.Count(r => r is null));
            Assert.All(results.Where(r => r is not null), r => Assert.IsType<CapacityException>(r));
            Assert.Equal(cap, rig.Docker.Containers.Keys.Count(k => k.StartsWith("deploy-")));
            Assert.Equal(cap, rig.Registry.GetAll().Count);
        }
    }

    [Fact]
    public async Task Concurrent_starts_never_exceed_the_memory_sum()
    {
        var rig = new Rig(o => Enforce(o, memory: 1000));
        rig.Docker.Latency = TimeSpan.FromMilliseconds(15);

        var results = await Task.WhenAll(Enumerable.Range(1, 10).Select(async i =>
        {
            try { await rig.Deployments.StartAsync(Rig.Request(Id(i), $"app-{i}", b => b.MemoryMb = 256), default); return (Exception?)null; }
            catch (Exception ex) { return ex; }
        }));

        Assert.Equal(3, results.Count(r => r is null));   // 3 x 256 = 768 fits, a 4th (1024) does not
        Assert.Equal(3, rig.Registry.GetAll().Count);
    }

    [Fact]
    public async Task Control_without_the_shared_capacity_lock_and_reservations_the_same_race_exceeds_the_cap()
    {
        // Two Runtime-side stacks that do NOT share a capacity lock or reservation ledger (what a check-then-start without a reservation looks like)
        // in front of one Docker. The interleaving is FORCED, not timed: neither stack's read of Docker is answered until BOTH have taken their snapshot,
        // so both read "room for one more" before either container can exist, whatever the scheduler does.
        var docker = new FakeDocker(Rig.CaddyName);
        var one = new Rig(o => Enforce(o, tenants: 1), docker);
        var two = new Rig(o => Enforce(o, tenants: 1), docker);

        var arrived = 0;
        var bothHaveRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        docker.AnswerGates["ListContainersAsync"] = async () =>
        {
            if (Interlocked.Increment(ref arrived) == 2) bothHaveRead.SetResult();
            if (await Task.WhenAny(bothHaveRead.Task, Task.Delay(TimeSpan.FromSeconds(10))) != bothHaveRead.Task)
                throw new TimeoutException("The second stack never read Docker while the first was still waiting: the two stacks are no longer independent, so this is no longer the control for the race.");
        };

        var results = await Task.WhenAll(
            Task.Run(async () => { try { await one.Deployments.StartAsync(Rig.Request(Id(1), "app-1"), default); return (Exception?)null; } catch (Exception ex) { return ex; } }),
            Task.Run(async () => { try { await two.Deployments.StartAsync(Rig.Request(Id(2), "app-2"), default); return (Exception?)null; } catch (Exception ex) { return ex; } }));

        Assert.True(results.Count(r => r is null) == 2, "OUTCOMES: " + string.Join(" || ", results.Select(r => r is null ? "ok" : r.GetType().Name + ": " + r.Message)));   // the cap of 1 was exceeded: this is what the shared lock and ledger prevent
        Assert.Equal(2, docker.Containers.Keys.Count(k => k.StartsWith("deploy-")));
    }

    [Fact]
    public async Task A_start_that_finishes_while_docker_is_being_read_is_still_counted()
    {
        // Admission B reads Docker; while that answer is on its way, start A finishes: its container now exists and its reservation is released. The
        // answer B receives was computed BEFORE the container existed, so only the reservation snapshot taken before the read can account for A.
        var rig = new Rig(o => Enforce(o, tenants: 1));
        using var reservationOfA = await rig.Capacity.AdmitAsync(Rig.Request(Id(1), "app-1"), new AppliedLimits(256, 0.25, 512, 128), default);

        rig.Docker.AfterListContainers = () =>
        {
            rig.Docker.AfterListContainers = null;                                         // once
            var container = rig.Docker.AddContainer(Tenant(Id(1)), running: true);          // A's container appears ...
            container.Parameters = new Docker.DotNet.Models.CreateContainerParameters
            {
                Labels = new Dictionary<string, string> { [TenantNaming.ManagedLabel] = "true", [TenantNaming.DeploymentIdLabel] = Id(1) },
                HostConfig = new Docker.DotNet.Models.HostConfig { Memory = 256L * 1024 * 1024, NanoCPUs = 250_000_000, StorageOpt = new Dictionary<string, string> { ["size"] = "512m" } },
            };
            reservationOfA.Dispose();                                                       // ... and A releases its reservation
        };

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Capacity.AdmitAsync(Rig.Request(Id(2), "app-2"), new AppliedLimits(256, 0.25, 512, 128), default));

        Assert.Contains("deployments 2 > 1", ex.Message);
    }

    [Fact]
    public async Task A_restart_between_removing_the_old_container_and_creating_the_new_one_still_reserves_its_limits()
    {
        // Audit finding (Stage 1.3): a restart replaces its container (the old one is removed, then the new one is created). In between, Docker shows
        // NEITHER, and a restart holds no reservation unless it takes one: a concurrent admission would see that deployment as using nothing.
        var rig = new Rig(o => Enforce(o, tenants: 1));
        await rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1"), default);
        rig.Docker.MethodLatency["RemoveContainerAsync"] = TimeSpan.FromMilliseconds(600);   // the removal takes effect at once and is answered late

        var restart = Task.Run(() => rig.Deployments.TryRestartAsync(Id(1), default));
        await Eventually(() => !rig.Docker.Containers.ContainsKey(Tenant(Id(1))));         // the old container is gone; the new one does not exist yet

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Capacity.AdmitAsync(Rig.Request(Id(2), "app-2"), new AppliedLimits(256, 0.25, 512, 128), default));

        Assert.Contains("deployments 2 > 1", ex.Message);
        Assert.Equal(RestartOutcome.Restarted, await restart);
        Assert.Contains(Tenant(Id(1)), rig.Docker.Containers.Keys);
    }

    [Fact]
    public async Task A_restart_releases_its_reservation_when_it_finishes_or_fails()
    {
        var rig = new Rig(o => Enforce(o, tenants: 2));
        await rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1"), default);

        Assert.Equal(RestartOutcome.Restarted, await rig.Deployments.TryRestartAsync(Id(1), default));
        rig.Docker.Faults["CreateImageAsync"] = new InvalidOperationException("injected: the registry is down");
        Assert.Equal(RestartOutcome.Failed, await rig.Deployments.TryRestartAsync(Id(1), default));   // the pull fails: the restart fails

        await rig.Deployments.StartAsync(Rig.Request(Id(2), "app-2"), default);   // the second slot is still free: nothing is left reserved
    }

    [Fact]
    public async Task Capacity_is_counted_exactly_once_for_a_deployment_that_has_both_a_reservation_and_a_container()
    {
        var rig = new Rig(o => Enforce(o, memory: 600));
        await rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1", b => b.MemoryMb = 256), default);
        using var holdOfOne = await rig.Capacity.HoldAsync(Id(1), new AppliedLimits(256, 0.25, 512, 128), default);   // container exists AND a reservation is held

        await rig.Deployments.StartAsync(Rig.Request(Id(2), "app-2", b => b.MemoryMb = 256), default);   // 256 + 256 = 512 <= 600: not 768

        Assert.NotNull(rig.Registry.Get(Id(2)));
    }

    [Fact]
    public async Task A_failed_start_releases_its_reservation()
    {
        var rig = new Rig(o => Enforce(o, tenants: 1));
        rig.Docker.AutoRegistry = false;
        await Assert.ThrowsAsync<ImagePullException>(() => rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1"), default));
        rig.Docker.AutoRegistry = true;

        await rig.Deployments.StartAsync(Rig.Request(Id(2), "app-2"), default);   // the one slot was not lost to the failed start
    }

    [Fact]
    public async Task A_cancelled_start_releases_its_reservation()
    {
        var rig = new Rig(o => Enforce(o, tenants: 1));
        var block = new TaskCompletionSource();
        rig.Docker.PullBlock = block.Task;
        var start = rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1"), default);
        await Eventually(() => rig.Docker.PullAuths.Count == 1);

        await rig.Deployments.StopAsync(Id(1), default);                           // a delete cancels the start that is pulling
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        rig.Docker.PullBlock = null;

        await rig.Deployments.StartAsync(Rig.Request(Id(2), "app-2"), default);
    }

    // ---- fail closed / restart ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task When_docker_cannot_be_read_nobody_is_admitted()
    {
        var rig = new Rig(o => Enforce(o));
        rig.Docker.Faults["ListContainersAsync"] = new InvalidOperationException("daemon unreachable");

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("cannot be determined", ex.Message);
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Containers.Create"));
    }

    [Fact]
    public async Task The_totals_survive_a_runtime_manager_restart_because_they_come_from_docker()
    {
        var first = new Rig(o => Enforce(o, tenants: 2));
        await first.Deployments.StartAsync(Rig.Request(Id(1), "app-1"), default);
        await first.Deployments.StartAsync(Rig.Request(Id(2), "app-2"), default);

        var restarted = new Rig(o => Enforce(o, tenants: 2), first.Docker, first.CaddyAdmin);   // empty registry, empty ledger, same Docker
        var ex = await Assert.ThrowsAsync<CapacityException>(() => restarted.Deployments.StartAsync(Rig.Request(Id(3), "app-3"), default));

        Assert.Contains("deployments 3 > 2", ex.Message);
    }

    [Fact]
    public async Task Starting_an_id_that_already_has_a_container_does_not_count_it_twice()
    {
        var first = new Rig(o => Enforce(o, tenants: 1));
        await first.Deployments.StartAsync(Rig.Request(Id(1), "app-1"), default);
        var restarted = new Rig(o => Enforce(o, tenants: 1), first.Docker, first.CaddyAdmin);   // registry-less: a start of the same id replaces its container

        await restarted.Deployments.StartAsync(Rig.Request(Id(1), "app-1"), default);
    }

    [Fact]
    public async Task A_health_check_restart_is_not_an_admission()
    {
        var rig = new Rig(o => Enforce(o, tenants: 1));
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        rig.Probe.AllUnhealthy = true;

        await rig.Health.RunOnceAsync(default);

        Assert.Equal(1, rig.Registry.Get(Rig.A)!.RestartCount);   // restarted although the VM is "full": it replaces its own container
    }

    [Fact]
    public async Task A_container_whose_limits_cannot_be_read_is_reserved_at_the_per_container_maximum_never_at_zero()
    {
        var rig = new Rig(o => Enforce(o, memory: 600));
        await rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1", b => b.MemoryMb = 64), default);
        rig.Docker.Containers[Tenant(Id(1))].Parameters!.HostConfig.Memory = 0;   // Docker reports no limit

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Id(2), "app-2", b => b.MemoryMb = 256), default));
        Assert.Contains("memory 768 MB", ex.Message);   // 512 (the maximum) + 256
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), "the condition did not become true");
    }
}
