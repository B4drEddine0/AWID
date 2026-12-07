using Awid.Gateway.ControlPlane;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// The PROPOSED capacity for the Deploy VM (Standard_B2s_v2, measured on 2026-11-17: 2 vCPU, 7881 MB RAM, 128 GB XFS data disk with about 125,700 MiB available), revised on
/// 2026-12-01 for the student-sized plans. The numbers are not defaults and are not configured anywhere; these tests only show how the six fields interact when they are set to
/// them, so the proposal can be judged by what it admits and refuses. Admission stays disabled until the operator sets them (docs/deploy-operations.md, "Proposed capacity").
///
/// The capacity is GLOBAL (every customer together) and separate from any plan: a plan's numbers are per-deployment ceilings and per-user counts, never reserved resources.
/// Only RUNNING deployments occupy it (a stopped deployment has no container).
/// </summary>
public sealed class CapacityProposalTests
{
    // The proposal: 12 running deployments, 4 GiB of memory limits, 1.5 vCPU of CPU limits, 24 GiB of disk quotas and 48 GiB of tenant images (MB = MiB, as the fields use).
    private const long TotalMemoryMb = 4096, TotalDiskMb = 24_576, TotalImageStorageMb = 49_152, MaxImageMb = 2048;
    private const double TotalCpu = 1.5;
    private const int Tenants = 12;

    // What the VM measured (read-only inspection): used only to show the headroom the proposal leaves.
    private const long VmMemoryMb = 7881, DataDiskAvailableMb = 125_693;
    private const double VmCpu = 2;

    private static void Propose(RuntimeOptions o)
    {
        o.CapacityMode = CapacityMode.Enforced;
        o.Capacity = new CapacityOptions { MaxTenants = Tenants, MaxTotalMemoryMb = TotalMemoryMb, MaxTotalCpuCores = TotalCpu, MaxTotalDiskMb = TotalDiskMb, MaxImageSizeMb = MaxImageMb, MaxTotalImageStorageMb = TotalImageStorageMb };
    }

    private static string Id(int n) => n.ToString("x8") + new string((char)48, 24);

    private static Task Start(Rig rig, int n, long memory, double cpu, long disk) =>
        rig.Deployments.StartAsync(Rig.Request(Id(n), $"app-{n}") with { MemoryMb = (int)memory, CpuCores = cpu, DiskMb = (int)disk }, default);

    private static (int MemoryMb, double Cpu, int DiskMb) Size(string plan) { var l = PlanCatalog.Find(plan)!.Limits; return (l.MaxMemoryMb, l.MaxCpuCores, l.MaxDiskMb); }

    [Fact]
    public void All_six_fields_are_set_so_enforced_mode_has_nothing_missing()
    {
        var o = new RuntimeOptions(); Propose(o);

        Assert.Empty(o.Capacity.Missing());
        Assert.Equal(CapacityMode.Enforced, o.CapacityMode);
    }

    [Fact]
    public async Task Twelve_small_deployments_fit_and_the_thirteenth_is_refused_by_the_count_alone()
    {
        // Small containers (256 MB, 0.1 vCPU, 512 MB, below any paid plan's ceilings): the platform's capacity is independent of the plans, and the count is what stops them.
        var (memory, cpu, disk) = (256, 0.1, 512);
        var rig = new Rig(Propose);
        for (var i = 1; i <= 12; i++) await Start(rig, i, memory, cpu, disk);

        var ex = await Assert.ThrowsAsync<CapacityException>(() => Start(rig, 13, memory, cpu, disk));

        Assert.Contains("deployments 13 > 12", ex.Message);
        Assert.DoesNotContain("memory", ex.Message);   // 13 x 256 = 3328 MB, 1.3 vCPU, 6.5 GB: everything else still has room
        Assert.DoesNotContain("CPU", ex.Message);
        Assert.DoesNotContain("disk", ex.Message);
    }

    [Fact]
    public async Task Cpu_binds_first_for_paid_sizes_six_starter_or_pro_sized_or_three_business_sized_deployments()
    {
        var (memory, cpu, disk) = Size(PlanCatalog.Pro);   // 512 MB, 0.25 vCPU, 1 GB (Starter is the same size)
        var rig = new Rig(Propose);
        for (var i = 1; i <= 6; i++) await Start(rig, i, memory, cpu, disk);
        var ex = await Assert.ThrowsAsync<CapacityException>(() => Start(rig, 7, memory, cpu, disk));
        Assert.Contains("CPU 1.75 > 1.5 cores", ex.Message);
        Assert.DoesNotContain("memory", ex.Message);   // 7 x 512 = 3584 MB: memory would hold 8

        var (bMemory, bCpu, bDisk) = Size(PlanCatalog.Business);   // 512 MB, 0.5 vCPU, 2 GB
        var business = new Rig(Propose);
        for (var i = 1; i <= 3; i++) await Start(business, i, bMemory, bCpu, bDisk);
        Assert.Contains("CPU 2 > 1.5 cores", (await Assert.ThrowsAsync<CapacityException>(() => Start(business, 4, bMemory, bCpu, bDisk))).Message);
    }

    [Fact]
    public async Task A_full_host_refuses_the_newcomer_and_leaves_every_running_deployment_running()
    {
        var (memory, cpu, disk) = Size(PlanCatalog.Business);
        var rig = new Rig(Propose);
        for (var i = 1; i <= 3; i++) await Start(rig, i, memory, cpu, disk);
        Dictionary<string, bool> before;
        lock (rig.Docker.Sync) before = rig.Docker.Containers.Values.ToDictionary(c => c.Name, c => c.Running);
        var mutations = rig.Mutations.Count();

        await Assert.ThrowsAsync<CapacityException>(() => Start(rig, 4, memory, cpu, disk));

        // Refused BEFORE anything was created, and nothing that ran was stopped, removed or changed to make room.
        Assert.Equal(mutations, rig.Mutations.Count());
        lock (rig.Docker.Sync) Assert.Equal(before, rig.Docker.Containers.Values.ToDictionary(c => c.Name, c => c.Running));
        Assert.All(before.Values, Assert.True);
        Assert.Empty(rig.Docker.RemovedWithVolumes);
    }

    [Fact]
    public void One_account_at_each_plans_running_limit_fits_the_proposal_saved_projects_cost_nothing()
    {
        foreach (var plan in PlanCatalog.All)
        {
            var l = plan.Limits;
            var (memory, cpu, disk) = ((long)l.MaxActiveDeployments * l.MaxMemoryMb, l.MaxActiveDeployments * l.MaxCpuCores, (long)l.MaxActiveDeployments * l.MaxDiskMb);
            Assert.True(l.MaxActiveDeployments <= Tenants && memory <= TotalMemoryMb && cpu <= TotalCpu + 1e-9 && disk <= TotalDiskMb,
                $"{plan.Name}: {l.MaxActiveDeployments} running = {memory} MB, {cpu} vCPU, {disk} MB");
            Assert.True(l.MaxSavedProjects >= l.MaxActiveDeployments, $"{plan.Name}: a plan keeps at least as many deployments as it runs");
        }
    }

    [Fact]
    public void The_image_budget_holds_every_running_tenants_largest_image_twice_which_is_what_an_update_needs_while_the_old_image_waits_for_the_garbage_collector()
    {
        Assert.True(Tenants * MaxImageMb * 2 <= TotalImageStorageMb, $"{Tenants} tenants x {MaxImageMb} MB x 2 (old + new) = {Tenants * MaxImageMb * 2} MB > {TotalImageStorageMb} MB");
        Assert.True(MaxImageMb <= TotalImageStorageMb / 4, "one image may not take more than a quarter of the image budget");
    }

    [Fact]
    public void The_proposal_leaves_the_vm_memory_cpu_and_disk_headroom_it_needs_for_everything_else_and_never_overcommits_memory_or_disk()
    {
        // Memory: hard container limits, never overcommitted. PostgreSQL, Caddy, the Runtime Manager, the Deploy API (.NET) and the OS keep at least 3 GiB.
        Assert.True(VmMemoryMb - TotalMemoryMb >= 3 * 1024, $"{VmMemoryMb - TotalMemoryMb} MB left for the host");
        // Disk: the sum of every quota a tenant could fill, the image budget and one transient pull stay under 80 % of the space available, so quotas are never overcommitted;
        // the rest is logs (10 MB x 3 per container), PostgreSQL, the build cache and a free-space margin.
        Assert.True(Tenants * 2048 <= TotalDiskMb, "every tenant at the largest per-deployment disk ceiling fits the disk total");
        var committed = TotalDiskMb + TotalImageStorageMb + MaxImageMb;
        Assert.True(committed <= DataDiskAvailableMb * 0.8, $"{committed} MB committed of {DataDiskAvailableMb} MB available (80 % ceiling {DataDiskAvailableMb * 0.8:0})");
        // CPU: the sum of tenant CEILINGS (1.5) leaves at least half a vCPU that tenants can never take from the host services.
        Assert.True(VmCpu - TotalCpu >= 0.5);
    }

    [Fact]
    public void Every_plans_per_deployment_ceilings_stay_inside_the_runtime_managers_per_tenant_bounds()
    {
        var bounds = new RuntimeOptions();    // the Runtime Manager's per-tenant minimum and maximum
        Assert.True(bounds.MaxMemoryMb <= TotalMemoryMb && bounds.MaxDiskMb <= TotalDiskMb && bounds.MaxCpuCores <= TotalCpu, "one tenant at the per-tenant maximum must fit alone");
        Assert.Equal(new DeployLimits(0, 0, 0, 0, 0, 0), PlanCatalog.Find(PlanCatalog.Free)!.Limits);   // the Free plan runs nothing on Deploy
        Assert.All(PlanCatalog.All.Where(p => p.Paid), p =>
        {
            Assert.InRange(p.Limits.MaxMemoryMb, bounds.MinMemoryMb, bounds.MaxMemoryMb);
            Assert.InRange(p.Limits.MaxCpuCores, bounds.MinCpuCores, bounds.MaxCpuCores);
            Assert.InRange(p.Limits.MaxDiskMb, bounds.MinDiskMb, bounds.MaxDiskMb);
        });
    }
}
