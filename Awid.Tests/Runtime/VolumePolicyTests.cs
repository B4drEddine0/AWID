using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// N3: the disk limit (XFS project quota on the writable layer) does not cover a volume, and an image that declares VOLUME gets an anonymous one
/// on the host. Such images are refused; a volume that nevertheless appears on a created container is caught after create; deleting a deployment
/// removes ITS anonymous volumes (only those) and never lists, prunes or removes any volume by name.
/// </summary>
public sealed class VolumePolicyTests
{
    private static string Tenant(string id) => ContainerManager.ContainerName(id);
    private static string Image => Rig.Image();

    [Fact]
    public async Task An_image_that_declares_a_volume_is_refused_before_any_container_exists()
    {
        var rig = new Rig();
        rig.Docker.AutoRegistry = false;
        rig.Docker.AddRegistryImage(Image, "/var/lib/data");

        var ex = await Assert.ThrowsAsync<ImagePolicyException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("VOLUME", ex.Message);
        Assert.Contains("/var/lib/data", ex.Message);
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Containers.Create"));
        Assert.Empty(rig.Docker.Volumes);                                       // no anonymous volume was ever created
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);        // the network of this start is removed again
    }

    [Fact]
    public async Task Every_declared_volume_is_named_in_the_refusal()
    {
        var rig = new Rig();
        rig.Docker.AutoRegistry = false;
        rig.Docker.AddRegistryImage(Image, "/b", "/a");

        var ex = await Assert.ThrowsAsync<ImagePolicyException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("/a, /b", ex.Message);
    }

    [Fact]
    public async Task A_volume_that_image_inspect_did_not_show_is_caught_on_the_created_container_and_cleaned_up_with_it()
    {
        // Docker's own truth is only visible at create: the image says nothing, the container gets an anonymous volume anyway.
        var rig = new Rig();
        rig.Docker.AutoRegistry = false;
        rig.Docker.AddRegistryImage(Image, "/data");
        rig.Docker.HideImageVolumes = true;

        var ex = await Assert.ThrowsAsync<AppliedConfigurationException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains(ex.Problems, p => p.Contains("mount(s): /data"));
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Containers.Start"));
        Assert.Empty(rig.Docker.Volumes);                                       // the anonymous volume went with the container: no leak
        Assert.Contains(Tenant(Rig.A), rig.Docker.RemovedWithVolumes);
    }

    [Fact]
    public async Task Deleting_a_deployment_removes_its_container_with_its_anonymous_volumes()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);

        await rig.Deployments.StopAsync(Rig.A, default);

        Assert.Contains(Tenant(Rig.A), rig.Docker.RemovedWithVolumes);          // the remove call asked for the container's own volumes to go
    }

    [Fact]
    public async Task Deleting_one_deployment_leaves_every_unrelated_volume_and_every_other_tenants_data_alone()
    {
        var rig = new Rig();
        rig.Docker.Volumes["operator-named-volume"] = null;                     // someone's named volume (not anonymous, not ours)
        rig.Docker.Volumes["pgdata"] = null;                                    // the Postgres volume of the compose stack
        await rig.Deployments.StartAsync(Rig.Request(Rig.A, "app-a"), default);
        await rig.Deployments.StartAsync(Rig.Request(Rig.B, "app-b"), default);
        rig.Docker.Volumes["anon-of-b"] = Tenant(Rig.B);                        // an anonymous volume that belongs to B

        await rig.Deployments.StopAsync(Rig.A, default);

        Assert.True(rig.Docker.Volumes.ContainsKey("operator-named-volume"));
        Assert.True(rig.Docker.Volumes.ContainsKey("pgdata"));
        Assert.True(rig.Docker.Volumes.ContainsKey("anon-of-b"));
        Assert.Contains(Tenant(Rig.B), rig.Docker.Containers.Keys);
    }

    [Fact]
    public async Task No_volume_is_ever_listed_pruned_or_removed_by_name()
    {
        var rig = new Rig();
        rig.Docker.Volumes["operator-named-volume"] = null;
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        await rig.Deployments.StopAsync(Rig.A, default);
        rig.Docker.AutoRegistry = false;
        await Assert.ThrowsAsync<ImagePullException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.B, "other-app", b => b.ImageRef = Rig.Image("not-in-the-registry")), default));
        await rig.Reconciler.ReconcileAsync(default);

        // FakeDocker throws for any Volumes API call, and the Runtime Manager never made one.
        Assert.DoesNotContain(rig.Docker.Calls, c => c.Contains("Volume", StringComparison.Ordinal));
        Assert.True(rig.Docker.Volumes.ContainsKey("operator-named-volume"));
    }

    [Fact]
    public void The_source_never_calls_a_volume_api()
    {
        // The behavioural tests above use a fake that would throw; this pins the source too: ContainerManager only ever sets RemoveVolumes on a container removal.
        var text = RepoSource.Code("Awid.Runtime/ContainerManager.cs");
        Assert.DoesNotContain("docker.Volumes", text);
        Assert.DoesNotContain("VolumePrune", text);
        Assert.Contains("RemoveVolumes = true", text);
    }
}
