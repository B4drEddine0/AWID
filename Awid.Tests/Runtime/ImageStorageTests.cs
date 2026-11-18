using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// Stage 1.5: tenant images are outside every container quota. A per-image limit, a total limit and a conservative garbage collector keep the image store bounded;
/// they touch only images from the configured registry, never one a container uses, never while a start is in flight. No default numbers: the limits are the
/// operator's, and in the default Enforced mode no tenant is admitted without them.
/// </summary>
public sealed class ImageStorageTests
{
    private const long Mb = 1024 * 1024;

    private static string Ref(string name) => Rig.Image(name);
    private static string Tenant(string id) => ContainerManager.ContainerName(id);

    private static Rig WithLimits(long? image = null, long? total = null, Action<RuntimeOptions>? more = null) =>
        new(o => { o.Capacity.MaxImageSizeMb = image; o.Capacity.MaxTotalImageStorageMb = total; more?.Invoke(o); });

    private static void Image(Rig rig, string name, long mb)
    {
        rig.Docker.AutoRegistry = false;
        rig.Docker.AddRegistryImage(Ref(name)).SizeBytes = mb * Mb;
    }

    // ---- per-image limit ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_image_over_the_per_image_limit_is_refused_and_removed_again()
    {
        var rig = WithLimits(image: 100);
        Image(rig, "big", 101);

        var ex = await Assert.ThrowsAsync<ImagePolicyException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A, tweak: b => b.ImageRef = Ref("big")), default));

        Assert.Contains("101 MB", ex.Message);
        Assert.Contains("100 MB", ex.Message);
        Assert.Empty(rig.Docker.LocalImages);                                              // not left on the disk
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Containers.Create"));
    }

    [Fact]
    public async Task An_image_exactly_at_the_limit_is_accepted()
    {
        var rig = WithLimits(image: 100);
        Image(rig, "exact", 100);

        await rig.Containers.StartAsync(Rig.Request(Rig.A, tweak: b => b.ImageRef = Ref("exact")), default);

        Assert.Contains(Tenant(Rig.A), rig.Docker.Containers.Keys);
    }

    [Fact]
    public async Task An_oversized_image_that_a_container_already_uses_is_not_removed()
    {
        // The same digest is already running for another deployment: the engine (and this code) never removes an image a container uses.
        var rig = WithLimits(image: 1000);
        Image(rig, "shared", 50);
        await rig.Containers.StartAsync(Rig.Request(Rig.A, tweak: b => b.ImageRef = Ref("shared")), default);
        rig.Options.Capacity.MaxImageSizeMb = 10;                                           // the limit is lowered later

        await Assert.ThrowsAsync<ImagePolicyException>(() => rig.Containers.StartAsync(Rig.Request(Rig.B, "other", b => b.ImageRef = Ref("shared")), default));

        Assert.Single(rig.Docker.LocalImages);                                              // still there: deployment A runs it
        Assert.Contains(Tenant(Rig.A), rig.Docker.Containers.Keys);
    }

    [Fact]
    public async Task Without_limits_in_testing_mode_nothing_is_checked()
    {
        var rig = new Rig();   // TestingUnlimited, nothing configured
        Image(rig, "huge", 1_000_000);

        await rig.Containers.StartAsync(Rig.Request(Rig.A, tweak: b => b.ImageRef = Ref("huge")), default);
    }

    // ---- total limit ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_full_store_is_refused_before_anything_is_pulled_when_nothing_can_be_freed()
    {
        var rig = WithLimits(total: 120);
        Image(rig, "a", 60); Image(rig, "b", 60);
        await rig.Containers.StartAsync(Rig.Request(Rig.A, "app-a", b => b.ImageRef = Ref("a")), default);      // 60 of 120, in use
        await rig.Containers.StartAsync(Rig.Request(Rig.B, "app-b", b => b.ImageRef = Ref("b")), default);      // 120 of 120: exactly full, all of it in use
        var pulls = rig.Docker.PullAuths.Count;

        var ex = await Assert.ThrowsAsync<ImageStorageException>(() => rig.Containers.StartAsync(Rig.Request(Rig.C, "app-c", b => b.ImageRef = Ref("a")), default));

        Assert.Contains("full", ex.Message);
        Assert.Equal(pulls, rig.Docker.PullAuths.Count);                                    // refused BEFORE the pull
    }

    [Fact]
    public async Task Unused_images_are_freed_to_make_room_and_the_start_goes_on()
    {
        var rig = WithLimits(total: 100);
        Image(rig, "old", 80); Image(rig, "new", 60);
        await rig.Deployments.StartAsync(Rig.Request(Rig.A, "app-a", b => b.ImageRef = Ref("old")), default);
        await rig.Deployments.StopAsync(Rig.A, default);                                    // the image is now unused (80 MB of 100)
        rig.Time.Advance(ImageStorage.PullGrace + TimeSpan.FromMinutes(1));                  // past the grace an image gets after a pull (a start may still be about to use it)

        await rig.Containers.StartAsync(Rig.Request(Rig.B, "app-b", b => b.ImageRef = Ref("new")), default);   // 80 + 60 > 100: the unused one goes

        Assert.Equal([FakeDocker.ImageIdOf(Ref("new"))], rig.Docker.LocalImages.Values.Select(i => i.Id).Distinct().ToArray());
    }

    [Fact]
    public async Task A_pull_that_would_push_the_store_over_its_limit_is_refused_and_the_new_image_removed()
    {
        var rig = WithLimits(total: 100);
        Image(rig, "a", 70); Image(rig, "b", 70);
        await rig.Containers.StartAsync(Rig.Request(Rig.A, "app-a", b => b.ImageRef = Ref("a")), default);      // 70 in use

        var ex = await Assert.ThrowsAsync<ImageStorageException>(() => rig.Containers.StartAsync(Rig.Request(Rig.B, "app-b", b => b.ImageRef = Ref("b")), default));

        Assert.Contains("removed again", ex.Message);
        Assert.Equal([FakeDocker.ImageIdOf(Ref("a"))], rig.Docker.LocalImages.Values.Select(i => i.Id).Distinct().ToArray());
        Assert.DoesNotContain(Tenant(Rig.B), rig.Docker.Containers.Keys);
    }

    // ---- what is counted and what is touched --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Only_images_from_the_configured_registry_are_counted_or_ever_removed()
    {
        var rig = WithLimits(total: 100);
        rig.Docker.AddLocalImage("docker.io/library/postgres@sha256:" + new string('1', 64)).SizeBytes = 5_000 * Mb;   // infrastructure
        rig.Docker.AddLocalImage("docker.io/library/busybox@sha256:" + new string('2', 64)).SizeBytes = 5 * Mb;        // the quota test image
        Image(rig, "mine", 10);
        await rig.Containers.StartAsync(Rig.Request(Rig.A, tweak: b => b.ImageRef = Ref("mine")), default);   // 10 of 100: the 5 GB of infrastructure does not count

        Assert.Equal(10 * Mb, await rig.Images.TotalBytesAsync(default));
        await rig.Deployments.StopAsync(Rig.A, default);
        rig.Time.Advance(ImageStorage.PullGrace + TimeSpan.FromMinutes(1));                  // past the grace an image gets after a pull (a start may still be about to use it)
        rig.Time.Advance(TimeSpan.FromDays(30));
        await rig.Images.CollectAsync(TimeSpan.Zero, default);
        await rig.Images.CollectAsync(TimeSpan.Zero, default);

        Assert.Equal(2, rig.Docker.LocalImages.Count);                                      // postgres and busybox are still there
        Assert.All(rig.Docker.LocalImages.Keys, k => Assert.StartsWith("docker.io/", k));
    }

    // ---- the garbage collector ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_unused_image_is_removed_only_after_the_retention_has_passed()
    {
        var rig = WithLimits(total: 10_000);
        Image(rig, "a", 10);
        await rig.Deployments.StartAsync(Rig.Request(Rig.A, tweak: b => b.ImageRef = Ref("a")), default);
        await rig.Deployments.StopAsync(Rig.A, default);
        rig.Time.Advance(ImageStorage.PullGrace + TimeSpan.FromMinutes(1));                  // past the grace an image gets after a pull (a start may still be about to use it)
        var retention = TimeSpan.FromHours(24);

        Assert.Equal(0, await rig.Images.CollectAsync(retention, default));                  // first seen unused: the clock starts
        rig.Time.Advance(retention - TimeSpan.FromMinutes(1));
        Assert.Equal(0, await rig.Images.CollectAsync(retention, default));
        rig.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await rig.Images.CollectAsync(retention, default));

        Assert.Empty(rig.Docker.LocalImages);
    }

    [Fact]
    public async Task An_image_used_again_starts_its_clock_over()
    {
        var rig = WithLimits(total: 10_000);
        Image(rig, "a", 10);
        await rig.Deployments.StartAsync(Rig.Request(Rig.A, tweak: b => b.ImageRef = Ref("a")), default);
        await rig.Deployments.StopAsync(Rig.A, default);
        rig.Time.Advance(ImageStorage.PullGrace + TimeSpan.FromMinutes(1));                  // past the grace an image gets after a pull (a start may still be about to use it)
        var retention = TimeSpan.FromHours(24);
        await rig.Images.CollectAsync(retention, default);
        rig.Time.Advance(TimeSpan.FromHours(23));

        await rig.Deployments.StartAsync(Rig.Request(Rig.B, "app-b", b => b.ImageRef = Ref("a")), default);   // used again
        await rig.Images.CollectAsync(retention, default);                                    // seen in use: the entry is dropped
        await rig.Deployments.StopAsync(Rig.B, default);
        await rig.Images.CollectAsync(retention, default);                                    // unused again: clock starts now
        rig.Time.Advance(TimeSpan.FromHours(2));

        Assert.Equal(0, await rig.Images.CollectAsync(retention, default));                  // 2 hours into a fresh 24
        Assert.Single(rig.Docker.LocalImages);
    }

    [Fact]
    public async Task An_image_used_by_a_stopped_container_is_kept()
    {
        var rig = WithLimits(total: 10_000);
        rig.Docker.EngineRefusesInUseImageDelete = false;                                    // so that only this code's own check can keep it
        Image(rig, "a", 10);
        await rig.Deployments.StartAsync(Rig.Request(Rig.A, tweak: b => b.ImageRef = Ref("a")), default);
        rig.Time.Advance(ImageStorage.PullGrace + TimeSpan.FromMinutes(1));                  // past the pull grace: only the container keeps it
        rig.Docker.Containers[Tenant(Rig.A)].Running = false;                                // it may be started again

        await rig.Images.CollectAsync(TimeSpan.Zero, default);
        await rig.Images.CollectAsync(TimeSpan.Zero, default);

        Assert.Single(rig.Docker.LocalImages);
    }

    [Fact]
    public async Task Nothing_is_collected_while_another_start_is_pulling_and_collection_resumes_afterwards()
    {
        // Between the end of a pull and its verification the image is not yet known to be wanted: a concurrent collection must not remove it.
        var rig = WithLimits(total: 10_000);
        Image(rig, "pulling", 10);
        var stale = rig.Docker.AddLocalImage(Ref("stale"));
        stale.SizeBytes = 10 * Mb;
        rig.Time.Advance(ImageStorage.PullGrace + TimeSpan.FromMinutes(1));
        await rig.Images.CollectAsync(TimeSpan.FromHours(1), default);                      // the stale image is first seen now
        rig.Time.Advance(TimeSpan.FromHours(2));
        var release = new TaskCompletionSource();
        rig.Docker.PullBlock = release.Task;
        var start = rig.Containers.StartAsync(Rig.Request(Rig.A, tweak: b => b.ImageRef = Ref("pulling")), default);
        while (rig.Docker.PullAuths.Count == 0) await Task.Delay(5);

        Assert.Equal(0, await rig.Images.CollectAsync(TimeSpan.FromHours(1), default));      // a pull is in flight
        Assert.Contains(stale.Canonical, rig.Docker.LocalImages.Keys);

        rig.Docker.PullBlock = null;
        release.SetResult();
        await start;
        Assert.Equal(1, await rig.Images.CollectAsync(TimeSpan.FromHours(1), default));      // the scope ended with the start
        Assert.DoesNotContain(stale.Canonical, rig.Docker.LocalImages.Keys);
    }

    [Fact]
    public async Task A_failed_pull_ends_its_scope_so_collection_is_not_blocked_forever()
    {
        var rig = WithLimits(total: 10_000);
        rig.Docker.AutoRegistry = false;                                                     // the image is not in the registry: the pull fails
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Containers.StartAsync(Rig.Request(Rig.A, tweak: b => b.ImageRef = Ref("missing")), default));
        var stale = rig.Docker.AddLocalImage(Ref("stale"));
        stale.SizeBytes = 10 * Mb;
        rig.Time.Advance(ImageStorage.PullGrace + TimeSpan.FromMinutes(1));

        Assert.Equal(1, await rig.Images.CollectAsync(TimeSpan.Zero, default));
    }

    [Fact]
    public async Task The_code_itself_keeps_an_image_a_container_uses_without_relying_on_the_engine_to_refuse()
    {
        var rig = WithLimits(total: 10_000);
        rig.Docker.EngineRefusesInUseImageDelete = false;
        Image(rig, "a", 10);
        await rig.Deployments.StartAsync(Rig.Request(Rig.A, tweak: b => b.ImageRef = Ref("a")), default);
        rig.Time.Advance(ImageStorage.PullGrace + TimeSpan.FromMinutes(1));

        Assert.Equal(0, await rig.Images.CollectAsync(TimeSpan.Zero, default));
        Assert.Equal(0, await rig.Images.CollectAsync(TimeSpan.Zero, default));

        Assert.Single(rig.Docker.LocalImages);
    }

    [Fact]
    public async Task A_container_created_between_listing_and_removal_keeps_its_image_because_removal_is_never_forced()
    {
        var rig = WithLimits(total: 10_000);
        var local = rig.Docker.AddLocalImage(Ref("racy"));
        local.SizeBytes = 10 * Mb;
        rig.Time.Advance(ImageStorage.PullGrace + TimeSpan.FromMinutes(1));
        await rig.Images.CollectAsync(TimeSpan.FromHours(1), default);                       // first sight: the clock starts
        rig.Time.Advance(TimeSpan.FromHours(2));
        rig.Docker.AfterListContainers = () =>
        {
            rig.Docker.AfterListContainers = null;                                          // once: a start creates a container from the image right now
            rig.Docker.Containers["racy"] = new FakeDocker.FakeContainer { Name = "racy", ImageId = local.Id, Running = true };
        };

        Assert.Equal(0, await rig.Images.CollectAsync(TimeSpan.FromHours(1), default));

        Assert.Single(rig.Docker.LocalImages);                                              // the engine refused the non-forced delete
    }

    [Fact]
    public async Task An_image_that_was_just_pulled_is_not_collected_before_a_container_uses_it_even_with_zero_retention()
    {
        // The start that pulled it is about to create its container; removing the image now would break that start.
        var rig = WithLimits(total: 10_000);
        var local = rig.Docker.AddLocalImage(Ref("fresh"));
        local.SizeBytes = 10 * Mb;
        await rig.Images.VerifyPulledAsync(new Docker.DotNet.Models.ImageInspectResponse { ID = local.Id, Size = local.SizeBytes, RepoDigests = [local.Canonical] }, default);

        Assert.Equal(0, await rig.Images.CollectAsync(TimeSpan.Zero, default));
        rig.Time.Advance(ImageStorage.PullGrace - TimeSpan.FromSeconds(1));
        Assert.Equal(0, await rig.Images.CollectAsync(TimeSpan.Zero, default));
        Assert.Single(rig.Docker.LocalImages);

        rig.Time.Advance(TimeSpan.FromSeconds(2));                                           // no container ever used it: now it can go
        Assert.Equal(1, await rig.Images.CollectAsync(TimeSpan.Zero, default));
        Assert.Empty(rig.Docker.LocalImages);
    }

    [Fact]
    public async Task The_image_that_was_just_pulled_survives_the_collection_triggered_by_its_own_verification()
    {
        var rig = WithLimits(total: 100);
        Image(rig, "old", 60); Image(rig, "new", 60);
        await rig.Deployments.StartAsync(Rig.Request(Rig.A, "app-a", b => b.ImageRef = Ref("old")), default);
        await rig.Deployments.StopAsync(Rig.A, default);
        rig.Time.Advance(ImageStorage.PullGrace + TimeSpan.FromMinutes(1));                  // past the grace an image gets after a pull (a start may still be about to use it)

        await rig.Deployments.StartAsync(Rig.Request(Rig.B, "app-b", b => b.ImageRef = Ref("new")), default);

        Assert.Contains(Tenant(Rig.B), rig.Docker.Containers.Keys);                          // it started: its image was not collected from under it
    }

    [Fact]
    public async Task A_removal_the_engine_refuses_is_not_an_error()
    {
        var rig = WithLimits(total: 10_000);
        Image(rig, "a", 10);
        await rig.Deployments.StartAsync(Rig.Request(Rig.A, tweak: b => b.ImageRef = Ref("a")), default);
        await rig.Deployments.StopAsync(Rig.A, default);
        rig.Time.Advance(ImageStorage.PullGrace + TimeSpan.FromMinutes(1));                  // past the grace an image gets after a pull (a start may still be about to use it)
        rig.Docker.Faults["DeleteImageAsync"] = new Docker.DotNet.DockerApiException(System.Net.HttpStatusCode.Conflict, "in use");

        Assert.Equal(0, await rig.Images.CollectAsync(TimeSpan.Zero, default));

        Assert.Single(rig.Docker.LocalImages);                                              // tried again later
    }

    // ---- configuration ------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("MaxImageSizeMb")]
    [InlineData("MaxTotalImageStorageMb")]
    public void In_enforced_mode_both_image_limits_are_required_and_named(string missing)
    {
        var rig = new Rig(o =>
        {
            o.CapacityMode = CapacityMode.Enforced;
            o.Capacity = new CapacityOptions { MaxTenants = 10, MaxTotalMemoryMb = 10_000, MaxTotalCpuCores = 10, MaxTotalDiskMb = 100_000, MaxImageSizeMb = 100, MaxTotalImageStorageMb = 1000 };
            if (missing == "MaxImageSizeMb") o.Capacity.MaxImageSizeMb = null; else o.Capacity.MaxTotalImageStorageMb = null;
        });

        Assert.Contains(missing, rig.Capacity.ConfigurationProblem());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_collection_interval_that_is_not_positive_cannot_make_the_loop_spin(int seconds)
    {
        Assert.Equal(TimeSpan.FromMinutes(15), ImageGarbageCollector.EffectiveInterval(TimeSpan.FromSeconds(seconds)));
        Assert.Equal(TimeSpan.FromMinutes(3), ImageGarbageCollector.EffectiveInterval(TimeSpan.FromMinutes(3)));
    }

    [Fact]
    public void The_defaults_invent_no_limit_and_the_retention_is_a_policy_not_a_capacity()
    {
        var o = new RuntimeOptions();
        Assert.Null(o.Capacity.MaxImageSizeMb);
        Assert.Null(o.Capacity.MaxTotalImageStorageMb);
        Assert.Equal(CapacityMode.Enforced, o.CapacityMode);
        Assert.Equal(TimeSpan.FromHours(24), o.ImageRetention);
    }

    [LinuxFact]
    public async Task A_full_store_is_a_503_through_the_running_service()
    {
        var rig = WithLimits(total: 100);
        Image(rig, "a", 70); Image(rig, "b", 70);
        await rig.Containers.StartAsync(Rig.Request(Rig.A, "app-a", b => b.ImageRef = Ref("a")), default);
        await using var host = await RuntimeApiHost.StartAsync(rig);

        var response = await host.PostAsync(Rig.Request(Rig.B, "app-b", b => b.ImageRef = Ref("b")));

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
