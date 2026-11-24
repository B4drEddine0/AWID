using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// The PROPOSED capacity for the Deploy VM, measured on 2026-11-17 (2 vCPU, 7881 MB RAM, 128 GB XFS data disk with about 125,700 MiB available): the numbers are not defaults and are not configured anywhere;
/// these tests only show how the six fields interact when they are set to them, so the proposal can be judged by what it admits and refuses. Admission stays disabled until the operator sets them
/// (docs/deploy-operations.md section 8).
/// </summary>
public sealed class CapacityProposalTests
{
    // The proposal: 4 GiB / 1 CPU / 60 GiB of tenant limits, 20 GiB of tenant images, in the unit the fields use (MB = MiB here), plus the two fields the proposal derives.
    private const long TotalMemoryMb = 4096, TotalDiskMb = 61_440, TotalImageStorageMb = 20_480, MaxImageMb = 2048;
    private const double TotalCpu = 1.0;
    private const int Tenants = 4;

    // What the VM measured (read-only inspection): used only to show the headroom the proposal leaves.
    private const long VmMemoryMb = 7881, DataDiskAvailableMb = 125_693;

    private static void Propose(RuntimeOptions o)
    {
        o.CapacityMode = CapacityMode.Enforced;
        o.Capacity = new CapacityOptions { MaxTenants = Tenants, MaxTotalMemoryMb = TotalMemoryMb, MaxTotalCpuCores = TotalCpu, MaxTotalDiskMb = TotalDiskMb, MaxImageSizeMb = MaxImageMb, MaxTotalImageStorageMb = TotalImageStorageMb };
    }

    private static string Id(int n) => n.ToString("x8") + new string((char)48, 24);

    // The sizes the Deploy API really asks for (DeployEndpoints defaults: 256 MB, 0.25 CPU, 512 MB; capped by the plan: beta and starter 256/0.5/512 and 2 deployments per user; pro 512/1.0/2048 and 5).
    private static Task Start(Rig rig, int n, long memory, double cpu, long disk) =>
        rig.Deployments.StartAsync(Rig.Request(Id(n), $"app-{n}") with { MemoryMb = (int)memory, CpuCores = cpu, DiskMb = (int)disk }, default);

    [Fact]
    public void All_six_fields_are_set_so_enforced_mode_has_nothing_missing()
    {
        var o = new RuntimeOptions(); Propose(o);

        Assert.Empty(o.Capacity.Missing());
        Assert.Equal(CapacityMode.Enforced, o.CapacityMode);
    }

    [Fact]
    public async Task Four_default_sized_tenants_fit_and_the_fifth_is_refused_by_the_tenant_count_and_by_cpu_together()
    {
        var rig = new Rig(Propose);
        for (var i = 1; i <= 4; i++) await Start(rig, i, 256, 0.25, 512);

        var ex = await Assert.ThrowsAsync<CapacityException>(() => Start(rig, 5, 256, 0.25, 512));

        Assert.Contains("deployments 5 > 4", ex.Message);
        Assert.Contains("CPU 1.25 > 1 cores", ex.Message);
        Assert.DoesNotContain("memory", ex.Message);        // memory and disk are nowhere near their limits
        Assert.DoesNotContain("disk", ex.Message);
    }

    [Fact]
    public async Task Cpu_is_the_binding_resource_two_tenants_at_the_starter_maximum_fill_the_cpu_with_two_tenants_to_spare()
    {
        var rig = new Rig(Propose);
        await Start(rig, 1, 256, 0.5, 512);
        await Start(rig, 2, 256, 0.5, 512);

        var ex = await Assert.ThrowsAsync<CapacityException>(() => Start(rig, 3, 256, 0.5, 512));

        Assert.Contains("CPU 1.5 > 1 cores", ex.Message);
        Assert.DoesNotContain("deployments", ex.Message);   // the count (4) is not what stopped it
    }

    [Fact]
    public async Task One_pro_sized_tenant_takes_the_whole_cpu_ceiling()
    {
        var rig = new Rig(Propose);
        await Start(rig, 1, 512, 1.0, 2048);

        var ex = await Assert.ThrowsAsync<CapacityException>(() => Start(rig, 2, 256, 0.25, 512));

        Assert.Contains("CPU 1.25 > 1 cores", ex.Message);
    }

    [Fact]
    public void Memory_and_disk_have_room_to_spare_at_every_plan_size_so_only_cpu_decides_how_many_tenants_fit()
    {
        // tenants that fit by each resource, per tenant size: floor(total / size)
        foreach (var (memory, cpu, disk) in new[] { (256L, 0.25, 512L), (256L, 0.5, 512L), (512L, 1.0, 2048L) })
        {
            var byMemory = TotalMemoryMb / memory; var byCpu = (long)Math.Floor(TotalCpu / cpu + 1e-9); var byDisk = TotalDiskMb / disk;
            Assert.True(byCpu <= byMemory && byCpu <= byDisk, $"{memory} MB / {cpu} CPU / {disk} MB: cpu {byCpu}, memory {byMemory}, disk {byDisk}");
        }
        Assert.Equal(4, (long)Math.Floor(TotalCpu / 0.25));   // at the default size CPU allows exactly the proposed tenant count, so MaxTenants is a safety net, not a second limit
    }

    [Fact]
    public void The_image_budget_holds_every_running_tenants_largest_image_twice_which_is_what_an_update_needs_while_the_old_image_waits_for_the_garbage_collector()
    {
        Assert.True(Tenants * MaxImageMb * 2 <= TotalImageStorageMb, $"{Tenants} tenants x {MaxImageMb} MB x 2 (old + new) = {Tenants * MaxImageMb * 2} MB > {TotalImageStorageMb} MB");
        Assert.True(MaxImageMb <= TotalImageStorageMb / 4, "one image may not take more than a quarter of the image budget");
    }

    [Fact]
    public void The_proposal_leaves_the_vm_memory_and_disk_headroom_it_needs_for_everything_else()
    {
        // Memory: PostgreSQL, Caddy, the Runtime Manager, the Deploy API (.NET) and the OS live outside the tenant ceiling. Keep at least 3 GiB for them.
        Assert.True(VmMemoryMb - TotalMemoryMb >= 3 * 1024, $"{VmMemoryMb - TotalMemoryMb} MB left for the host");
        // Disk: tenant limits + image budget are 80 GiB of the ~122.7 GiB available; the rest is logs (10 MB x 3 per container), PostgreSQL, build cache, the transient overshoot of one
        // pull per concurrent start (<= MaxImageSizeMb) and a 20 % free-space margin.
        var committed = TotalDiskMb + TotalImageStorageMb + MaxImageMb;
        Assert.True(committed <= DataDiskAvailableMb * 0.8, $"{committed} MB committed of {DataDiskAvailableMb} MB available (80 % ceiling {DataDiskAvailableMb * 0.8:0})");
        // CPU: the sum of tenant limits (1) leaves one of the two vCPUs to the host services: nothing is oversubscribed.
        Assert.True(TotalCpu <= 2 - 1);
    }

    [Fact]
    public void Per_deployment_limits_of_the_deploy_api_stay_inside_the_runtime_managers_per_tenant_bounds_and_inside_the_totals()
    {
        var limits = new RuntimeOptions();    // the Runtime Manager's per-tenant minimum and maximum
        Assert.True(limits.MaxMemoryMb <= TotalMemoryMb && limits.MaxDiskMb <= TotalDiskMb && limits.MaxCpuCores <= TotalCpu, "one tenant at the per-tenant maximum must fit alone");
        Assert.True(256 >= limits.MinMemoryMb && 0.25 >= limits.MinCpuCores && 512 >= limits.MinDiskMb, "the default request is above the per-tenant minimum");
    }
}
