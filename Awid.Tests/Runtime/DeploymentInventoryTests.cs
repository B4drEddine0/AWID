using System.Net;
using System.Text.Json;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// Stage 1.4: the inventory the Deploy API compares with its database. It must name EVERYTHING that can be left behind for a deployment (containers running or
/// not, networks, routes, registry entries, a teardown that has begun), name nothing that is not a deployment, and say "I could not look" (an error) rather
/// than "nothing there" when Docker cannot be read.
/// </summary>
public sealed class DeploymentInventoryTests
{
    private static string Tenant(string id) => ContainerManager.ContainerName(id);

    [Fact]
    public async Task An_empty_runtime_manager_lists_nothing_and_never_the_infrastructure()
    {
        var rig = new Rig();   // Caddy and the infra network exist but carry no managed label
        Assert.Empty(await rig.Inventory.ListAsync(default));
    }

    [Fact]
    public async Task Running_and_exited_containers_are_listed_sorted()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.B, "app-b"), default);
        await rig.Deployments.StartAsync(Rig.Request(Rig.A, "app-a"), default);
        rig.Docker.Containers[Tenant(Rig.B)].Running = false;

        Assert.Equal([Rig.A, Rig.B], await rig.Inventory.ListAsync(default));
    }

    [Fact]
    public async Task A_network_left_behind_on_its_own_is_listed()
    {
        var rig = new Rig();
        rig.Docker.AddTenantNetwork(Rig.C);

        Assert.Equal([Rig.C], await rig.Inventory.ListAsync(default));
    }

    [Fact]
    public async Task A_route_left_behind_on_its_own_is_listed()
    {
        var rig = new Rig();
        await rig.Caddy.UpsertRouteAsync(Rig.C, "ghost", "172.31.7.5", 8080, default);

        Assert.Equal([Rig.C], await rig.Inventory.ListAsync(default));
    }

    [Fact]
    public async Task A_start_in_flight_and_a_teardown_that_has_begun_are_listed_even_before_anything_exists_in_docker()
    {
        var rig = new Rig();
        rig.Registry.BeginProvisioning(Rig.Request(Rig.A));
        rig.Registry.BeginStopping(Rig.B);

        Assert.Equal([Rig.A, Rig.B], await rig.Inventory.ListAsync(default));
    }

    [Fact]
    public async Task Each_deployment_is_listed_once_however_many_things_it_left()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);   // container + network + route + registry entry

        Assert.Equal([Rig.A], await rig.Inventory.ListAsync(default));
    }

    [Fact]
    public async Task Things_that_are_not_deployments_are_not_listed()
    {
        var rig = new Rig();
        var c = rig.Docker.AddContainer("someone-elses", running: true);
        c.Parameters = new Docker.DotNet.Models.CreateContainerParameters { Labels = new Dictionary<string, string> { [TenantNaming.ManagedLabel] = "true", [TenantNaming.DeploymentIdLabel] = "not-a-valid-id" } };
        rig.Docker.AddNetwork("some-network", new Dictionary<string, string>(), new Dictionary<string, string> { [TenantNaming.ManagedLabel] = "true", [TenantNaming.DeploymentIdLabel] = "../../etc" });

        Assert.Empty(await rig.Inventory.ListAsync(default));
    }

    [Fact]
    public async Task A_registry_entry_with_an_invalid_id_is_never_listed()
    {
        // BeginStopping takes any string (the HTTP layer validates ids first); the inventory is the last line before the Deploy API acts on a name.
        var rig = new Rig();
        rig.Registry.BeginStopping("../../etc/passwd");
        rig.Registry.BeginStopping(Rig.A);

        Assert.Equal([Rig.A], await rig.Inventory.ListAsync(default));
    }

    [Fact]
    public async Task When_caddy_cannot_be_read_the_docker_side_is_still_listed()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        rig.CaddyAdmin.Interceptor = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);

        Assert.Equal([Rig.A], await rig.Inventory.ListAsync(default));   // shorter is safe: the Deploy API only removes what is NAMED
    }

    [Fact]
    public async Task When_docker_cannot_be_read_the_inventory_fails_instead_of_saying_nothing_is_there()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        rig.Docker.Faults["ListContainersAsync"] = new InvalidOperationException("daemon unreachable");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Inventory.ListAsync(default));
    }

    [Fact]
    public async Task The_inventory_removes_and_changes_nothing()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        var mutations = rig.Mutations.Count();
        var routeCalls = rig.CaddyAdmin.Log.Count(l => !l.StartsWith("GET"));

        await rig.Inventory.ListAsync(default);

        Assert.Equal(mutations, rig.Mutations.Count());
        Assert.Equal(routeCalls, rig.CaddyAdmin.Log.Count(l => !l.StartsWith("GET")));
    }

    [LinuxFact]
    public async Task The_endpoint_returns_the_ids()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        await using var host = await RuntimeApiHost.StartAsync(rig);

        var response = await host.Client.GetAsync("deployments");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal([Rig.A], body.GetProperty("deploymentIds").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [LinuxFact]
    public async Task The_endpoint_is_a_503_when_docker_cannot_be_read()
    {
        var rig = new Rig();
        rig.Docker.Faults["ListContainersAsync"] = new InvalidOperationException("daemon unreachable");
        await using var host = await RuntimeApiHost.StartAsync(rig);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.Client.GetAsync("deployments")).StatusCode);
    }
}
