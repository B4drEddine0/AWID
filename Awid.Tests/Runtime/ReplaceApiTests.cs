using System.Net;
using System.Text.Json;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// <c>PUT /deployments/{id}</c> on the Runtime Manager's socket API: the statuses a replacement answers with, and the <c>X-Awid-Rolled-Back</c> header that tells the Deploy API whether
/// a failed replacement changed anything. Linux only (a Unix socket), like the other API tests.
/// </summary>
public sealed class ReplaceApiTests
{
    private static StartRequest Old() => Rig.Request(Rig.A);

    private static StartRequest New(string? id = null) =>
        Rig.Request(id ?? Rig.A, "my-app", b => { b.ImageRef = Rig.Image("app2", digest: "sha256:" + new string('1', 64)); b.Port = 9090; b.MemoryMb = 384; });

    private static async Task<Rig> RunningAsync(Action<RuntimeOptions>? configure = null)
    {
        var rig = new Rig(configure);
        await rig.Deployments.StartAsync(Old(), default);
        rig.Registry.RecordSuccess(Rig.A);
        return rig;
    }

    private static string? RolledBackHeader(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-Awid-Rolled-Back", out var values) ? values.Single() : null;

    [LinuxFact]
    public async Task A_replacement_answers_200_with_the_same_id_and_hostname_and_a_new_container()
    {
        var rig = await RunningAsync();
        var oldContainer = rig.Registry.Get(Rig.A)!.ContainerId;
        await using var host = await RuntimeApiHost.StartAsync(rig);

        var response = await host.PutAsync(Rig.A, New());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(Rig.A, body.GetProperty("deploymentId").GetString());
        Assert.Equal("https://my-app.awid.tech", body.GetProperty("publicUrl").GetString());
        Assert.NotEqual(oldContainer, body.GetProperty("containerId").GetString());
        Assert.Null(RolledBackHeader(response));
        ReplaceTests.AssertConsistent(rig, Rig.A, New());
    }

    [LinuxFact]
    public async Task An_unknown_deployment_is_404_and_a_mismatching_or_invalid_id_is_400_and_nothing_is_created()
    {
        var rig = await RunningAsync();
        await using var host = await RuntimeApiHost.StartAsync(rig);
        var mutations = rig.Mutations.Count();

        Assert.Equal(HttpStatusCode.NotFound, (await host.PutAsync(Rig.B, New(Rig.B))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PutAsync(Rig.B, New(Rig.A))).StatusCode);          // the body names another deployment than the path
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PutAsync("not-an-id", New())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PutAsync(Rig.A, Rig.Request(Rig.A, "my-app", b => b.ImageRef = "evil.example.com/x/y@sha256:" + new string('0', 64)))).StatusCode);   // the image policy applies

        Assert.Equal(mutations, rig.Mutations.Count());
        ReplaceTests.AssertConsistent(rig, Rig.A, Old());
    }

    [LinuxFact]
    public async Task A_deployment_being_deleted_is_409_and_a_full_VM_is_503_and_neither_says_anything_was_rolled_back()
    {
        var rig = await RunningAsync(o =>
        {
            o.CapacityMode = CapacityMode.Enforced;
            o.Capacity = new CapacityOptions { MaxTenants = 10, MaxTotalMemoryMb = 300, MaxTotalCpuCores = 10, MaxTotalDiskMb = 100_000, MaxImageSizeMb = 100_000, MaxTotalImageStorageMb = 1_000_000 };
        });
        await using var host = await RuntimeApiHost.StartAsync(rig);

        var tooBig = await host.PutAsync(Rig.A, Rig.Request(Rig.A, "my-app", b => b.MemoryMb = 512));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, tooBig.StatusCode);
        Assert.Null(RolledBackHeader(tooBig));                                                  // nothing was changed, so nothing is "rolled back"
        ReplaceTests.AssertConsistent(rig, Rig.A, Old());

        rig.Registry.BeginStopping(Rig.A);
        var stopping = await host.PutAsync(Rig.A, Rig.Request(Rig.A, "my-app", b => b.MemoryMb = 128));
        Assert.Equal(HttpStatusCode.Conflict, stopping.StatusCode);
        Assert.Null(RolledBackHeader(stopping));
    }

    [LinuxFact]
    public async Task A_failure_after_the_old_container_was_removed_is_reported_with_its_status_and_says_the_previous_container_runs_again()
    {
        var rig = await RunningAsync();
        await using var host = await RuntimeApiHost.StartAsync(rig);
        rig.Docker.Faults["CreateContainerAsync"] = new InvalidOperationException("injected: create failed");

        var response = await host.PutAsync(Rig.A, New());

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("true", RolledBackHeader(response));
        Assert.Contains("injected: create failed", await response.Content.ReadAsStringAsync());
        ReplaceTests.AssertConsistent(rig, Rig.A, Old());
    }

    [LinuxFact]
    public async Task A_failure_that_is_not_the_servers_fault_keeps_its_own_status_and_still_reports_the_rollback()
    {
        var rig = await RunningAsync();
        await using var host = await RuntimeApiHost.StartAsync(rig);
        rig.Docker.AutoRegistry = false;                                                        // the new image does not exist: a 502, and the old container never stopped

        var response = await host.PutAsync(Rig.A, New());

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("true", RolledBackHeader(response));
        ReplaceTests.AssertConsistent(rig, Rig.A, Old());
    }

    [LinuxFact]
    public async Task A_failure_whose_restoration_failed_too_says_so()
    {
        var rig = await RunningAsync();
        await using var host = await RuntimeApiHost.StartAsync(rig);
        rig.Docker.Faults["CreateContainerAsync"] = new InvalidOperationException("injected");
        rig.Docker.FaultsAreSticky = true;

        var response = await host.PutAsync(Rig.A, New());

        Assert.Equal("false", RolledBackHeader(response));
        var status = JsonDocument.Parse(await (await host.GetAsync(Rig.A)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.Null, status.GetProperty("containerId").ValueKind);          // the status endpoint names no container either
    }

    [LinuxFact]
    public async Task A_start_through_POST_is_still_answered_exactly_as_before()
    {
        var rig = new Rig();
        await using var host = await RuntimeApiHost.StartAsync(rig);

        Assert.Equal(HttpStatusCode.Created, (await host.PostAsync(Old())).StatusCode);
        var duplicate = await host.PostAsync(Old());
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Null(RolledBackHeader(duplicate));
        rig.Docker.AutoRegistry = false;
        Assert.Equal(HttpStatusCode.BadGateway, (await host.PostAsync(Rig.Request(Rig.B, "other-app", b => b.ImageRef = Rig.Image("unknown-app")))).StatusCode);   // an image the registry does not have
    }
}
