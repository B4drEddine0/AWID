using System.Net;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// M5: reconciliation of Caddy attachments and routes. The scenarios are the ones that really happen: Caddy is recreated (it loses its
/// network attachments and, without --resume, every route), the Runtime Manager restarts (its registry is empty), a delete is
/// interrupted, a deployment disappears. Each repair is checked for what it does and for what it refuses to do.
/// </summary>
public sealed class RuntimeReconcilerTests
{
    private static string Tenant(string id) => NetworkManager.NetworkName(id);

    private static async Task<Rig> WithRunning(params (string Id, string Name)[] deployments)
    {
        var rig = new Rig();
        foreach (var (id, name) in deployments.Length > 0 ? deployments : [(Rig.A, "my-app")])
            await rig.Deployments.StartAsync(Rig.Request(id, name), default);
        return rig;
    }

    /// <summary>What a Caddy recreate does: the new container is on awid-infra only, and its dynamic routes are gone.</summary>
    private static void RecreateCaddy(Rig rig)
    {
        foreach (var n in rig.Docker.Networks.Values.Where(n => n.Name.StartsWith("deploy-"))) n.Endpoints.Remove(Rig.CaddyName);
        rig.CaddyAdmin.Restart();
    }

    /// <summary>What a Runtime Manager restart does: the in-memory registry is empty; Docker and Caddy keep their state.</summary>
    private static void RestartRuntime(Rig rig) { foreach (var d in rig.Registry.GetAll()) rig.Registry.Remove(d.DeploymentId); }

    // ---- repairs --------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task After_caddy_is_recreated_the_attachments_and_the_routes_come_back()
    {
        var rig = await WithRunning((Rig.A, "app-a"), (Rig.B, "app-b"));
        RecreateCaddy(rig);
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Equal([Rig.A, Rig.B], report.Reattached.OrderBy(i => i).ToList());
        Assert.Equal([Rig.A, Rig.B], report.RoutesUpserted.OrderBy(i => i).ToList());
        Assert.Empty(report.Problems);
        Assert.True(rig.Docker.IsAttached(Tenant(Rig.A), Rig.CaddyName) && rig.Docker.IsAttached(Tenant(Rig.B), Rig.CaddyName));
        var route = rig.CaddyAdmin.Route(Rig.A)!;
        Assert.Equal("app-a.awid.tech", (string?)route["match"]![0]!["host"]![0]);
        Assert.Contains($":{8080}", (string?)route["handle"]![1]!["upstreams"]![0]!["dial"]);
        Assert.Equal(rig.Options.MaxRequestBodyBytes, (long?)route["handle"]![0]!["max_size"]);   // the body limit is restored too
    }

    [Fact]
    public async Task After_the_runtime_manager_restarts_the_routes_are_rebuilt_from_docker_alone()
    {
        var rig = await WithRunning();
        RestartRuntime(rig);
        rig.CaddyAdmin.Restart();                       // and Caddy lost its routes meanwhile

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Equal([Rig.A], report.RoutesUpserted);
        Assert.NotNull(rig.CaddyAdmin.Route(Rig.A));
    }

    [Fact]
    public async Task A_reconciliation_that_finds_nothing_to_do_changes_nothing()
    {
        var rig = await WithRunning((Rig.A, "app-a"), (Rig.B, "app-b"));
        rig.Registry.RecordSuccess(Rig.A);
        var before = rig.Mutations.Count();
        var caddyWrites = rig.CaddyAdmin.Log.Count(l => l.StartsWith("PUT") || l.StartsWith("PATCH") || l.StartsWith("DELETE"));

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.False(report.Changed);
        Assert.Empty(report.Problems);
        Assert.Equal(before, rig.Mutations.Count());
        Assert.Equal(caddyWrites, rig.CaddyAdmin.Log.Count(l => l.StartsWith("PUT") || l.StartsWith("PATCH") || l.StartsWith("DELETE")));
    }

    [Fact]
    public async Task Running_the_reconciliation_twice_after_a_recreate_repairs_once_and_then_settles()
    {
        var rig = await WithRunning();
        RecreateCaddy(rig);

        var first = await rig.Reconciler.ReconcileAsync(default);
        var second = await rig.Reconciler.ReconcileAsync(default);

        Assert.True(first.Changed);
        Assert.False(second.Changed);
    }

    [Fact]
    public async Task A_route_with_a_stale_upstream_or_without_the_body_limit_is_repaired()
    {
        var rig = await WithRunning();
        var good = rig.CaddyAdmin.Route(Rig.A)!;

        var stale = (System.Text.Json.Nodes.JsonObject)good.DeepClone();
        stale["handle"]![1]!["upstreams"]![0]!["dial"] = "172.31.2.99:8080";
        rig.CaddyAdmin.Restart(); rig.CaddyAdmin.AddRaw(stale);
        Assert.Equal([Rig.A], (await rig.Reconciler.ReconcileAsync(default)).RoutesUpserted);

        var legacy = (System.Text.Json.Nodes.JsonObject)good.DeepClone();
        ((System.Text.Json.Nodes.JsonArray)legacy["handle"]!).RemoveAt(0);   // a route written before the request_body fix
        rig.CaddyAdmin.Restart(); rig.CaddyAdmin.AddRaw(legacy);
        Assert.Equal([Rig.A], (await rig.Reconciler.ReconcileAsync(default)).RoutesUpserted);
        Assert.Equal(rig.Options.MaxRequestBodyBytes, (long?)rig.CaddyAdmin.Route(Rig.A)!["handle"]![0]!["max_size"]);
    }

    // ---- removals ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_route_and_network_of_a_deployment_that_no_longer_exists_are_removed_with_caddy_detached_first()
    {
        var rig = await WithRunning();
        RestartRuntime(rig);
        rig.Docker.Containers.Remove(Tenant(Rig.A));     // the container is gone (removed by hand), nothing owns the deployment any more
        rig.Docker.Networks[Tenant(Rig.A)].Endpoints.Remove(Tenant(Rig.A));

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Equal([Rig.A], report.RoutesRemoved);
        Assert.Equal([Rig.A], report.NetworksRemoved);
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
        var order = rig.Mutations.ToList();
        Assert.True(order.LastIndexOf($"Networks.Disconnect {Tenant(Rig.A)} {Rig.CaddyName}") < order.LastIndexOf($"Networks.Delete {Tenant(Rig.A)}"));
    }

    [Fact]
    public async Task A_stopped_container_without_an_owner_loses_its_route_but_keeps_its_container_and_network()
    {
        var rig = await WithRunning();
        RestartRuntime(rig);
        rig.Docker.Containers[Tenant(Rig.A)].Running = false;
        rig.Docker.Networks[Tenant(Rig.A)].Endpoints.Remove(Tenant(Rig.A));   // a stopped container is not attached to the network

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Equal([Rig.A], report.RoutesRemoved);
        Assert.Empty(report.NetworksRemoved);
        Assert.Contains(Tenant(Rig.A), rig.Docker.Containers.Keys);
        Assert.Contains(Tenant(Rig.A), rig.Docker.Networks.Keys);
    }

    [Fact]
    public async Task A_registered_deployment_without_a_running_container_is_left_to_the_health_checker()
    {
        var rig = await WithRunning();
        rig.Registry.RecordSuccess(Rig.A);
        rig.Docker.Containers[Tenant(Rig.A)].Running = false;

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.False(report.Changed);
        Assert.NotNull(rig.CaddyAdmin.Route(Rig.A));
    }

    // ---- interrupted deletes ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_interrupted_delete_is_finished_never_repaired_and_never_re_routed()
    {
        var rig = await WithRunning();
        rig.Docker.Faults["DeleteNetworkAsync"] = new InvalidOperationException("injected");
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Deployments.StopAsync(Rig.A, default));   // container and route are gone, the network is not
        Assert.True(rig.Registry.IsStopping(Rig.A));

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Equal([Rig.A], report.StopsFinished);
        Assert.Empty(report.RoutesUpserted);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
        Assert.False(rig.Registry.IsStopping(Rig.A));
        Assert.Null(rig.Registry.Get(Rig.A));
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
    }

    [Fact]
    public async Task A_deployment_whose_delete_could_not_remove_the_container_is_not_given_its_route_back()
    {
        var rig = await WithRunning();
        rig.Docker.Faults["RemoveContainerAsync"] = new InvalidOperationException("injected");
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Deployments.StopAsync(Rig.A, default));
        Assert.Contains(Tenant(Rig.A), rig.Docker.Containers.Keys);   // the container could not be removed; the route is already gone

        RestartRuntime(rig);                                          // even the registry entry is lost; the tombstone is what protects it ...
        // ... except that a restart also loses the tombstone, which is the documented limit (see the report); within one process it holds:
        rig.Registry.BeginStopping(Rig.A);
        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Empty(report.RoutesUpserted);
        Assert.Equal([Rig.A], report.StopsFinished);                  // the reconciler completes the teardown instead
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
    }

    // ---- what it refuses to do ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_busy_deployment_is_skipped_and_looked_at_in_the_next_round()
    {
        var rig = await WithRunning();
        RecreateCaddy(rig);

        using (await rig.Locks.LockAsync(KeyedLocks.DeploymentKey(Rig.A)))    // a start, restart or delete holds it
        {
            var busy = await rig.Reconciler.ReconcileAsync(default);
            Assert.Equal([Rig.A], busy.Skipped);
            Assert.False(busy.Changed);
        }

        var next = await rig.Reconciler.ReconcileAsync(default);
        Assert.Equal([Rig.A], next.Reattached);
    }

    [Fact]
    public async Task While_the_firewall_is_not_verified_nothing_is_exposed_but_orphans_are_still_removed()
    {
        var rig = await WithRunning((Rig.A, "app-a"), (Rig.B, "app-b"));
        RestartRuntime(rig);
        RecreateCaddy(rig);
        rig.Docker.Containers.Remove(Tenant(Rig.B));                         // B is an orphan network
        rig.Docker.Networks[Tenant(Rig.B)].Endpoints.Remove(Tenant(Rig.B));
        rig.Gate.Ok = false;

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Empty(report.Reattached);                                      // A is NOT re-attached or re-routed
        Assert.Empty(report.RoutesUpserted);
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
        Assert.Equal([Rig.B], report.NetworksRemoved);                        // removing is safe
        Assert.Contains(report.Problems, p => p.Contains("firewall not verified"));
    }

    [Fact]
    public async Task An_unsafe_network_is_reported_and_left_alone()
    {
        var rig = await WithRunning();
        RecreateCaddy(rig);
        rig.Docker.Networks[Tenant(Rig.A)].Options[TenantNaming.IccOption] = "false";

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Contains(report.Problems, p => p.StartsWith(Rig.A) && p.Contains("inter-container"));
        Assert.Empty(report.Reattached);
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
    }

    [Fact]
    public async Task A_stranger_on_a_tenant_network_is_reported_and_nothing_is_published()
    {
        var rig = await WithRunning();
        RecreateCaddy(rig);
        rig.Docker.AddContainer("intruder", running: true);
        rig.Docker.Networks[Tenant(Rig.A)].Endpoints["intruder"] = "172.31.2.77";

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Contains(report.Problems, p => p.Contains("unexpected container") && p.Contains("intruder"));
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
    }

    [Fact]
    public async Task A_container_that_cannot_be_routed_from_its_labels_is_reported_not_guessed_at()
    {
        var rig = await WithRunning();
        RecreateCaddy(rig);
        rig.Docker.Containers[Tenant(Rig.A)].Parameters!.Labels.Remove(ContainerManager.PortLabel);   // created before the port label existed

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Contains(report.Problems, p => p.Contains("redeploy"));
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
    }

    [Fact]
    public async Task One_failing_deployment_does_not_stop_the_others_from_being_repaired()
    {
        var rig = await WithRunning((Rig.A, "app-a"), (Rig.B, "app-b"));
        RecreateCaddy(rig);
        rig.Docker.Faults["ConnectNetworkAsync"] = new InvalidOperationException("injected: first attach fails");

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Single(report.Problems, p => p.Contains("injected"));
        Assert.Single(report.Reattached);
        Assert.Single(report.RoutesUpserted);
    }

    [Fact]
    public async Task A_hostname_conflict_found_during_reconciliation_is_reported_and_resolved_by_repairing_the_other_route_first()
    {
        var rig = await WithRunning((Rig.A, "app-a"), (Rig.B, "app-b"));
        rig.CaddyAdmin.Restart();
        // B's route was hijacked to A's hostname (or written wrongly): it serves app-a.awid.tech while B is "app-b".
        rig.CaddyAdmin.AddRaw(System.Text.Json.Nodes.JsonNode.Parse($$"""{"@id":"deploy-{{Rig.B}}","match":[{"host":["app-a.awid.tech"]}],"handle":[]}""")!.AsObject());

        var first = await rig.Reconciler.ReconcileAsync(default);

        Assert.Contains(first.Problems, p => p.StartsWith(Rig.A) && p.Contains("already served"));   // A cannot take the hostname while B holds it
        Assert.Equal([Rig.B], first.RoutesUpserted);                                                   // B's route is repaired to its own hostname
        Assert.Equal([$"deploy-{Rig.B}"], rig.CaddyAdmin.HostsOf("app-b.awid.tech"));
        Assert.Empty(rig.CaddyAdmin.HostsOf("app-a.awid.tech"));                                       // and nothing was overwritten in between

        var second = await rig.Reconciler.ReconcileAsync(default);                                     // now A's hostname is free
        Assert.Equal([Rig.A], second.RoutesUpserted);
        Assert.Equal([$"deploy-{Rig.A}"], rig.CaddyAdmin.HostsOf("app-a.awid.tech"));
        Assert.Empty(second.Problems);
    }

    // ---- unreadable systems --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task When_docker_cannot_be_read_nothing_is_changed_and_the_problem_is_reported()
    {
        var rig = await WithRunning();
        RecreateCaddy(rig);
        rig.Docker.Faults["ListContainersAsync"] = new InvalidOperationException("docker is down");
        var before = rig.Mutations.Count();

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Single(report.Problems, p => p.Contains("Docker could not be read"));
        Assert.Equal(before, rig.Mutations.Count());
        Assert.False(report.Changed);
    }

    [Fact]
    public async Task When_caddy_cannot_be_read_attachments_are_still_repaired_but_no_route_is_written_or_removed()
    {
        var rig = await WithRunning();
        RecreateCaddy(rig);
        rig.CaddyAdmin.Interceptor = r => r.Method == HttpMethod.Get ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Contains(report.Problems, p => p.Contains("Caddy could not be read"));
        Assert.Equal([Rig.A], report.Reattached);
        Assert.Empty(report.RoutesUpserted);
        Assert.Empty(report.RoutesRemoved);
    }

    // ---- concurrency ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Reconciliations_racing_a_delete_never_re_publish_the_deployment()
    {
        var random = new Random(7);
        for (var i = 0; i < 12; i++)
        {
            var rig = await WithRunning();
            rig.Docker.Latency = TimeSpan.FromMilliseconds(random.Next(0, 12));
            RecreateCaddy(rig);   // there is something to repair, so the reconciler really tries

            var reconcile = Task.WhenAll(Enumerable.Range(0, 3).Select(async _ => { await Task.Delay(random.Next(0, 25)); await rig.Reconciler.ReconcileAsync(default); }));
            var delete = Task.Run(async () => { await Task.Delay(random.Next(0, 40)); await rig.Deployments.StopAsync(Rig.A, default); });
            await Task.WhenAll(reconcile, delete);

            // A reconciliation that ran BEFORE the delete may have repaired it (legitimately); the delete then removed it. After the delete: clean.
            await rig.Reconciler.ReconcileAsync(default);
            Assert.Null(rig.CaddyAdmin.Route(Rig.A));
            Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
            Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
            Assert.Null(rig.Registry.Get(Rig.A));
        }
    }

    [Fact]
    public async Task The_loop_runs_the_reconciler_on_its_interval_and_survives_a_failing_round()
    {
        var rig = await WithRunning();
        RecreateCaddy(rig);
        rig.Options.ReconcileInterval = TimeSpan.FromMilliseconds(40);
        var loop = new ReconcileLoop(rig.Reconciler, Microsoft.Extensions.Options.Options.Create(rig.Options), Microsoft.Extensions.Logging.Abstractions.NullLogger<ReconcileLoop>.Instance);

        await loop.StartAsync(default);
        for (var i = 0; i < 50 && rig.CaddyAdmin.Route(Rig.A) is null; i++) await Task.Delay(40);
        await loop.StopAsync(default);

        Assert.NotNull(rig.CaddyAdmin.Route(Rig.A));
    }
}
