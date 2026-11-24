using System.Net;
using Awid.Runtime;
using Docker.DotNet.Models;

namespace Awid.Tests.Runtime;

/// <summary>
/// Container lifecycle against an in-memory Docker: what is created and in which order, hardening, the IPv6 option, the
/// firewall gate, partial failures and their clean-up, teardown order, and Caddy re-attachment after a recreate.
/// </summary>
public sealed class ContainerManagerTests
{
    private static string Tenant(string id) => NetworkManager.NetworkName(id);

    // ---- a normal start --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Start_creates_the_network_then_the_container_then_starts_it_and_attaches_caddy_in_that_order()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);

        Assert.Equal(
        [
            $"Networks.Create {Tenant(Rig.A)}",
            $"Containers.Remove {Tenant(Rig.A)}",   // the idempotent "remove any old container" step; absent here, so a no-op
            $"Containers.Create {Tenant(Rig.A)}",
            $"Containers.Start {Tenant(Rig.A)}",
            $"Networks.Connect {Tenant(Rig.A)} {Rig.CaddyName}",
        ], rig.Mutations.Where(c => !c.StartsWith("Containers.Stop")).ToList());
    }

    [Fact]
    public async Task The_tenant_is_on_its_own_network_only_and_caddy_is_the_only_other_member()
    {
        var rig = new Rig();
        var (_, ip) = await rig.Containers.StartAsync(Rig.Request(Rig.A), default);

        var members = rig.Docker.Networks[Tenant(Rig.A)].Endpoints.Keys.OrderBy(k => k).ToList();
        Assert.Equal([Rig.CaddyName, Tenant(Rig.A)], members);
        Assert.True(IPNetwork.Parse(rig.Options.TenantAddressPool).Contains(IPAddress.Parse(ip)));
        // not on infra, not on the default bridge:
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks["awid-deploy_infra-net"].Endpoints.Keys);
        var inspect = await rig.Docker.Client.Containers.InspectContainerAsync(Tenant(Rig.A), default);
        Assert.Equal([Tenant(Rig.A)], inspect.NetworkSettings.Networks.Keys.ToList());
    }

    [Fact]
    public async Task The_container_is_hardened_and_has_no_way_to_reach_host_sockets_or_the_host_network()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A, tweak: b => b.MemoryMb = 100_000), default);

        var host = rig.Docker.Containers[Tenant(Rig.A)].Parameters!.HostConfig;
        Assert.Equal(Tenant(Rig.A), host.NetworkMode);                  // never "host", never "bridge"
        Assert.Equal(["ALL"], host.CapDrop.ToList());                   // includes NET_RAW and NET_ADMIN: no ARP/ND spoofing
        Assert.Empty(host.CapAdd);
        Assert.False(host.Privileged);
        Assert.Contains("no-new-privileges:true", host.SecurityOpt);
        Assert.Null(host.Binds);                                        // so never /var/run/docker.sock, /run/caddy or /run/awid-runtime
        Assert.Null(host.Mounts);
        Assert.Null(host.PortBindings);                                 // nothing published on the host
        Assert.False(host.PublishAllPorts);
        Assert.Null(host.Devices);
        Assert.Null(host.PidMode);
        Assert.Null(host.UsernsMode);
        Assert.Equal(rig.Options.MaxMemoryMb * 1024L * 1024L, host.Memory);   // clamped
    }

    [Fact]
    public async Task The_container_carries_the_labels_recovery_relies_on()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);

        var labels = rig.Docker.Containers[Tenant(Rig.A)].Parameters!.Labels;
        Assert.Equal(Rig.A, labels[TenantNaming.DeploymentIdLabel]);
        Assert.Equal("true", labels[TenantNaming.ManagedLabel]);
    }

    // ---- IPv6 ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Container_level_ipv6_disabling_is_off_by_default_until_verified_with_real_docker()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);

        Assert.False(new RuntimeOptions().DisableContainerIpv6);
        Assert.Null(rig.Docker.Containers[Tenant(Rig.A)].Parameters!.HostConfig.Sysctls);
        Assert.False(rig.Docker.Networks[Tenant(Rig.A)].EnableIPv6);    // Docker IPv6 stays disabled either way
    }

    [Fact]
    public async Task When_enabled_the_ipv6_stack_is_switched_off_inside_the_container()
    {
        var rig = new Rig(o => o.DisableContainerIpv6 = true);
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);

        var sysctls = rig.Docker.Containers[Tenant(Rig.A)].Parameters!.HostConfig.Sysctls;
        Assert.Equal("1", sysctls["net.ipv6.conf.all.disable_ipv6"]);
        Assert.Equal("1", sysctls["net.ipv6.conf.default.disable_ipv6"]);
        Assert.False(rig.Docker.Networks[Tenant(Rig.A)].EnableIPv6);
    }

    [Fact]
    public async Task A_container_that_ends_up_with_a_global_ipv6_address_is_refused_and_everything_is_removed()
    {
        var rig = new Rig();
        rig.Docker.OnStart = c => c.GlobalIPv6 = "2001:db8::2";

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("global IPv6", ex.Message);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
    }

    // ---- the firewall gate and validation ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Nothing_starts_while_the_firewall_is_not_verified()
    {
        var rig = new Rig();
        rig.Gate.Ok = false;

        var ex = await Assert.ThrowsAsync<FirewallNotVerifiedException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("not verified", ex.Message);
        Assert.Empty(rig.Docker.Calls);   // not a single Docker call, so no network and no container
    }

    [Fact]
    public async Task The_gate_is_checked_on_every_start()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);   // a restart
        // Start: the early check, then one right before Caddy is attached (the exposure). The restart: the early check; Caddy is still attached, so no second exposure.
        Assert.Equal(3, rig.Gate.Checks);
    }

    [Fact]
    public async Task An_invalid_request_is_rejected_before_anything_is_checked_or_created()
    {
        var rig = new Rig();
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Containers.StartAsync(Rig.Request("abc123"), default));
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A, "admin"), default));
        Assert.Empty(rig.Docker.Calls);
        Assert.Equal(0, rig.Gate.Checks);
    }

    [Fact]
    public async Task A_deployment_id_that_collides_on_the_bridge_name_is_refused_before_any_container_is_created()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);

        await Assert.ThrowsAsync<BridgeNameCollisionException>(() => rig.Containers.StartAsync(Rig.Request(Rig.CollidesWithA, "other-app"), default));

        Assert.DoesNotContain(Tenant(Rig.CollidesWithA), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(Tenant(Rig.CollidesWithA), rig.Docker.Networks.Keys);
    }

    // ---- partial failures ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("CreateContainerAsync")]
    [InlineData("StartContainerAsync")]
    [InlineData("ConnectNetworkAsync")]
    public async Task A_start_that_fails_half_way_removes_what_it_created(string failingCall)
    {
        var rig = new Rig();
        rig.Docker.Faults[failingCall] = new InvalidOperationException("injected");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
        Assert.True(rig.Docker.IsAttached("awid-deploy_infra-net", Rig.CaddyName));   // infra untouched
        Assert.Equal(["awid-deploy_infra-net"], rig.Docker.Networks.Keys.ToList());
    }

    [Fact]
    public async Task The_original_error_is_what_the_caller_sees_even_when_the_clean_up_also_fails()
    {
        var rig = new Rig();
        rig.Docker.Faults["ConnectNetworkAsync"] = new InvalidOperationException("the real problem");
        // the clean-up's network delete will also fail (sticky for "DeleteNetworkAsync")
        rig.Docker.Faults["DeleteNetworkAsync"] = new InvalidOperationException("clean-up problem");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Equal("the real problem", ex.Message);
        // The network is left behind labelled awid.managed, so reconciliation removes it later:
        var report = await rig.Reconciler.ReconcileAsync(default);
        Assert.Equal([Rig.A], report.NetworksRemoved);
    }

    [Fact]
    public async Task A_failed_restart_does_not_delete_the_network_of_a_deployment_that_already_existed()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);
        rig.Docker.Faults["StartContainerAsync"] = new InvalidOperationException("restart failed");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains(Tenant(Rig.A), rig.Docker.Networks.Keys);   // kept: the next health-check restart reuses it
    }

    [Fact]
    public async Task A_container_attached_to_an_unexpected_network_is_never_given_to_caddy_as_an_upstream()
    {
        var rig = new Rig();
        // The container ends up on awid-infra as well as on its own network.
        rig.Docker.OnStart = c => rig.Docker.Networks["awid-deploy_infra-net"].Endpoints[c.Name] = "172.30.0.9";

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("unexpected network", ex.Message);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);   // removed again, including its infra endpoint
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks["awid-deploy_infra-net"].Endpoints.Keys);
    }

    // ---- teardown ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Stopping_removes_the_container_then_detaches_caddy_then_removes_the_network()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);
        var before = rig.Docker.Calls.Count;

        await rig.Containers.StopAsync(Rig.A, default);

        var order = rig.Docker.Calls.Skip(before).Where(c => c.StartsWith("Containers.Remove") || c.StartsWith("Networks.Disconnect") || c.StartsWith("Networks.Delete")).ToList();
        Assert.Equal([$"Containers.Remove {Tenant(Rig.A)}", $"Networks.Disconnect {Tenant(Rig.A)} {Rig.CaddyName}", $"Networks.Delete {Tenant(Rig.A)}"], order);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
    }

    [Fact]
    public async Task Stopping_a_deployment_that_does_not_exist_is_a_no_op()
    {
        var rig = new Rig();
        await rig.Containers.StopAsync(Rig.A, default);
        Assert.Equal(["awid-deploy_infra-net"], rig.Docker.Networks.Keys.ToList());
    }

    [Fact]
    public async Task Stopping_with_an_invalid_id_never_reaches_docker()
    {
        var rig = new Rig();
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Containers.StopAsync("--help", default));
        Assert.Empty(rig.Docker.Calls);
    }

    [Fact]
    public async Task A_teardown_that_cannot_remove_the_network_reports_it_and_a_later_reconciliation_finishes_the_job()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);
        rig.Docker.Faults["DeleteNetworkAsync"] = new InvalidOperationException("busy");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Containers.StopAsync(Rig.A, default));
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);   // the container is gone ...
        Assert.Contains(Tenant(Rig.A), rig.Docker.Networks.Keys);           // ... the stale network is not

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Equal([Rig.A], report.NetworksRemoved);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
    }

    [Fact]
    public async Task A_container_that_cannot_be_removed_stops_the_teardown_before_the_network_is_touched()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);
        rig.Docker.Faults["RemoveContainerAsync"] = new InvalidOperationException("cannot remove");
        var before = rig.Docker.Calls.Count;

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Containers.StopAsync(Rig.A, default));

        Assert.DoesNotContain(rig.Docker.Calls.Skip(before), c => c.StartsWith("Networks.Disconnect") || c.StartsWith("Networks.Delete"));
        Assert.Contains(Tenant(Rig.A), rig.Docker.Networks.Keys);
    }

    // ---- two tenants: isolation of lifecycle ------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_tenants_get_separate_bridges_and_neither_is_a_member_of_the_others_network()
    {
        var rig = new Rig();
        var (_, ipA) = await rig.Containers.StartAsync(Rig.Request(Rig.A, "app-a"), default);
        var (_, ipB) = await rig.Containers.StartAsync(Rig.Request(Rig.B, "app-b"), default);

        Assert.NotEqual(rig.Docker.Networks[Tenant(Rig.A)].Options[TenantNaming.BridgeNameOption], rig.Docker.Networks[Tenant(Rig.B)].Options[TenantNaming.BridgeNameOption]);
        Assert.DoesNotContain(Tenant(Rig.B), rig.Docker.Networks[Tenant(Rig.A)].Endpoints.Keys);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks[Tenant(Rig.B)].Endpoints.Keys);
        Assert.NotEqual(ipA.Substring(0, ipA.LastIndexOf('.')), ipB.Substring(0, ipB.LastIndexOf('.')));   // different /24s
        // Caddy is the only container on both:
        var shared = rig.Docker.Networks[Tenant(Rig.A)].Endpoints.Keys.Intersect(rig.Docker.Networks[Tenant(Rig.B)].Endpoints.Keys).ToList();
        Assert.Equal([Rig.CaddyName], shared);
    }

    [Fact]
    public async Task Tearing_down_one_tenant_leaves_the_other_and_caddys_attachment_to_it_intact()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A, "app-a"), default);
        await rig.Containers.StartAsync(Rig.Request(Rig.B, "app-b"), default);

        await rig.Containers.StopAsync(Rig.A, default);

        Assert.True(rig.Docker.Containers[Tenant(Rig.B)].Running);
        Assert.True(rig.Docker.IsAttached(Tenant(Rig.B), Rig.CaddyName));
        Assert.True(rig.Docker.IsAttached(Tenant(Rig.B), Tenant(Rig.B)));
        Assert.True(rig.Docker.IsAttached("awid-deploy_infra-net", Rig.CaddyName));
    }

    // ---- recovery ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task After_caddy_is_recreated_reconciliation_reattaches_it_to_running_tenants_only()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A, "app-a"), default);
        await rig.Containers.StartAsync(Rig.Request(Rig.B, "app-b"), default);
        rig.Docker.Containers[Tenant(Rig.B)].Running = false;                    // B is stopped (not running)
        foreach (var n in rig.Docker.Networks.Values.Where(n => n.Name.StartsWith("deploy-"))) n.Endpoints.Remove(Rig.CaddyName);   // Caddy recreated

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Equal([Rig.A], report.Reattached);
        Assert.True(rig.Docker.IsAttached(Tenant(Rig.A), Rig.CaddyName));
        // B is stopped: it is not re-attached (nothing is exposed) and its network, which still holds the stopped container, is left alone.
        Assert.Contains(Tenant(Rig.B), rig.Docker.Networks.Keys);
        Assert.False(rig.Docker.IsAttached(Tenant(Rig.B), Rig.CaddyName));
    }


    // ---- status ----------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Status_of_a_missing_container_is_reported_as_not_found()
    {
        var rig = new Rig();
        var (running, restarts, error) = await rig.Containers.GetStatusAsync(Rig.A, default);
        Assert.False(running);
        Assert.Equal(0, restarts);
        Assert.Equal("Container not found", error);
    }
}
