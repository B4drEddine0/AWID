using Awid.Runtime;
using Docker.DotNet;

namespace Awid.Tests.Runtime;

/// <summary>
/// NetworkManager against an in-memory Docker (<see cref="FakeDocker"/>): bridge naming, the options that keep the firewall
/// policy valid, IPv6 enforcement, prefix collisions, Caddy attachment, teardown and recovery. These prove the Runtime
/// Manager asks Docker for the right thing; that Docker then builds the right bridge is checked with real Docker 29 in Stage 2.
/// </summary>
public sealed class NetworkManagerTests
{
    private static string Tenant(string id) => NetworkManager.NetworkName(id);

    // ---- creation: what is asked of Docker ------------------------------------------------------------------------------

    [Fact]
    public async Task A_tenant_network_gets_the_kernel_bridge_name_the_firewall_matches()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);

        var network = rig.Docker.Networks[Tenant(Rig.A)];
        Assert.Equal("deploy-aaaaaaaa", network.Options[TenantNaming.BridgeNameOption]);
        Assert.Matches("^deploy-[0-9a-f]{8}$", network.Options[TenantNaming.BridgeNameOption]);
    }

    [Fact]
    public async Task Inter_container_communication_is_not_disabled_because_that_would_cut_caddy_off_from_the_tenant()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);

        // Docker implements enable_icc=false as "-i br -o br -j DROP" (moby docker-v29.0.0, iptabler/network.go); with br_netfilter
        // loaded - which the firewall's physdev rule causes - that drops Caddy -> tenant too.
        Assert.Equal("true", rig.Docker.Networks[Tenant(Rig.A)].Options[TenantNaming.IccOption]);
        Assert.DoesNotContain(rig.Docker.Networks[Tenant(Rig.A)].Options, o => o.Key == TenantNaming.IccOption && o.Value == "false");
    }

    [Fact]
    public async Task IPv6_is_disabled_on_the_network_and_no_ipv6_subnet_is_configured()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);

        var network = rig.Docker.Networks[Tenant(Rig.A)];
        Assert.False(network.EnableIPv6);
        var response = await rig.Docker.Client.Networks.InspectNetworkAsync(network.Id, default);
        Assert.DoesNotContain(response.IPAM.Config, c => c.Subnet.Contains(':'));
    }

    [Fact]
    public async Task The_network_keeps_egress_and_is_labelled_as_managed()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);

        var network = rig.Docker.Networks[Tenant(Rig.A)];
        Assert.False(network.Internal);   // an internal network would give the tenant no egress at all; DOCKER-USER decides what is reachable
        Assert.Equal("true", network.Options[TenantNaming.MasqueradeOption]);
        Assert.Equal("bridge", network.Driver);
        Assert.Equal("true", network.Labels[TenantNaming.ManagedLabel]);
        Assert.Equal(Rig.A, network.Labels[TenantNaming.DeploymentIdLabel]);
    }

    [Fact]
    public async Task Ensure_is_idempotent_and_reports_whether_it_created_the_network()
    {
        var rig = new Rig();
        var first = await rig.Networks.EnsureNetworkAsync(Rig.A, default);
        var second = await rig.Networks.EnsureNetworkAsync(Rig.A, default);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Id, second.Id);
        Assert.Single(rig.Docker.Calls, c => c == $"Networks.Create {Tenant(Rig.A)}");
    }

    [Theory]
    [InlineData("abc123")]
    [InlineData("")]
    [InlineData("--help")]
    public async Task An_invalid_deployment_id_never_reaches_docker(string id)
    {
        var rig = new Rig();
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Networks.EnsureNetworkAsync(id, default));
        Assert.Empty(rig.Docker.Calls);
    }

    // ---- prefix collisions --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_second_deployment_whose_id_shares_the_8_hex_prefix_is_refused()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);

        var ex = await Assert.ThrowsAsync<BridgeNameCollisionException>(() => rig.Networks.EnsureNetworkAsync(Rig.CollidesWithA, default));

        Assert.Contains("deploy-aaaaaaaa", ex.Message);
        Assert.DoesNotContain(rig.Docker.Networks.Keys, n => n == Tenant(Rig.CollidesWithA));   // nothing was created for it
        Assert.DoesNotContain(rig.Docker.Calls, c => c == $"Networks.Create {Tenant(Rig.CollidesWithA)}");
    }

    [Fact]
    public async Task Deployments_with_different_prefixes_coexist_on_separate_bridges()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);
        await rig.Networks.EnsureNetworkAsync(Rig.B, default);

        Assert.NotEqual(rig.Docker.Networks[Tenant(Rig.A)].Options[TenantNaming.BridgeNameOption], rig.Docker.Networks[Tenant(Rig.B)].Options[TenantNaming.BridgeNameOption]);
    }

    [Fact]
    public async Task The_collision_is_detected_even_when_the_other_network_is_not_a_tenant_network()
    {
        var rig = new Rig();
        rig.Docker.AddNetwork("something-else", new Dictionary<string, string> { [TenantNaming.BridgeNameOption] = "deploy-aaaaaaaa" }, new Dictionary<string, string>());

        await Assert.ThrowsAsync<BridgeNameCollisionException>(() => rig.Networks.EnsureNetworkAsync(Rig.A, default));
    }

    // ---- stale / unsafe networks ----------------------------------------------------------------------------------------------

    public static TheoryData<string, Action<FakeDocker.FakeNetwork>, string> UnsafeNetworks => new()
    {
        { "docker default bridge name", n => n.Options.Remove(TenantNaming.BridgeNameOption), "kernel bridge name" },
        { "wrong bridge name", n => n.Options[TenantNaming.BridgeNameOption] = "br-123456789abc", "kernel bridge name" },
        { "icc disabled", n => n.Options[TenantNaming.IccOption] = "false", "inter-container" },
        { "ipv6 enabled", n => n.EnableIPv6 = true, "IPv6" },
        { "internal network", n => n.Internal = true, "internal" },
        { "masquerade off", n => n.Options[TenantNaming.MasqueradeOption] = "false", "masquerade" },
        { "routed gateway mode", n => n.Options["com.docker.network.bridge.gateway_mode_ipv4"] = "routed", "gateway_mode" },
        { "nat-unprotected gateway mode", n => n.Options["com.docker.network.bridge.gateway_mode_ipv4"] = "nat-unprotected", "gateway_mode" },
        { "trusted host interfaces", n => n.Options["com.docker.network.bridge.trusted_host_interfaces"] = "eth0", "trusted_host_interfaces" },
        { "not managed", n => n.Labels.Remove(TenantNaming.ManagedLabel), "awid.managed" },
        { "other deployment's label", n => n.Labels[TenantNaming.DeploymentIdLabel] = Rig.B, "awid.deployment-id" },
        { "other driver", n => n.Driver = "macvlan", "driver" },
    };

    [Theory]
    [MemberData(nameof(UnsafeNetworks))]
    public async Task An_existing_network_that_is_not_configured_as_required_is_refused_and_never_reused(string _, Action<FakeDocker.FakeNetwork> damage, string expectedProblem)
    {
        var rig = new Rig();
        rig.Docker.AddTenantNetwork(Rig.A, damage);

        var ex = await Assert.ThrowsAsync<NetworkConfigurationException>(() => rig.Networks.EnsureNetworkAsync(Rig.A, default));

        Assert.Contains(ex.Problems, p => p.Contains(expectedProblem, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(rig.Mutations);   // it was not "fixed" or deleted behind anyone's back
    }

    [Fact]
    public async Task A_correct_existing_network_is_reused()
    {
        var rig = new Rig();
        var existing = rig.Docker.AddTenantNetwork(Rig.A);

        var result = await rig.Networks.EnsureNetworkAsync(Rig.A, default);

        Assert.Equal(existing.Id, result.Id);
        Assert.False(result.Created);
        Assert.Empty(rig.Mutations);
    }

    // ---- Caddy attachment ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Caddy_is_attached_to_the_tenant_network_and_the_attachment_is_confirmed()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);

        await rig.Networks.AttachCaddyAsync(Rig.A, default);

        Assert.True(rig.Docker.IsAttached(Tenant(Rig.A), Rig.CaddyName));
        Assert.True(await rig.Networks.IsCaddyAttachedAsync(Rig.A, default));
        Assert.True(rig.Docker.IsAttached("awid-deploy_infra-net", Rig.CaddyName));   // still on infra: attaching adds, it does not move
    }

    [Fact]
    public async Task Attaching_twice_connects_once()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);

        await rig.Networks.AttachCaddyAsync(Rig.A, default);
        await rig.Networks.AttachCaddyAsync(Rig.A, default);

        Assert.Single(rig.Docker.Calls, c => c.StartsWith("Networks.Connect"));
    }

    [Fact]
    public async Task A_failed_connect_is_reported_and_leaves_caddy_unattached()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);
        rig.Docker.Faults["ConnectNetworkAsync"] = new InvalidOperationException("docker said no");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Networks.AttachCaddyAsync(Rig.A, default));

        Assert.False(rig.Docker.IsAttached(Tenant(Rig.A), Rig.CaddyName));
    }

    [Fact]
    public async Task Detaching_is_idempotent_and_forced()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);
        await rig.Networks.AttachCaddyAsync(Rig.A, default);

        await rig.Networks.DetachCaddyAsync(Rig.A, default);
        await rig.Networks.DetachCaddyAsync(Rig.A, default);

        Assert.False(rig.Docker.IsAttached(Tenant(Rig.A), Rig.CaddyName));
        Assert.Single(rig.Docker.Calls, c => c.StartsWith("Networks.Disconnect"));
    }

    [Fact]
    public async Task Detaching_from_a_network_that_does_not_exist_is_a_no_op()
    {
        var rig = new Rig();
        await rig.Networks.DetachCaddyAsync(Rig.A, default);
        Assert.Empty(rig.Mutations);
    }

    // ---- teardown -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Removing_a_network_detaches_caddy_first_then_deletes_it()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);
        await rig.Networks.AttachCaddyAsync(Rig.A, default);

        await rig.Networks.RemoveNetworkAsync(Rig.A, default);

        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
        var order = rig.Mutations.ToList();
        Assert.True(order.IndexOf($"Networks.Disconnect {Tenant(Rig.A)} {Rig.CaddyName}") < order.IndexOf($"Networks.Delete {Tenant(Rig.A)}"));
        Assert.True(rig.Docker.IsAttached("awid-deploy_infra-net", Rig.CaddyName));   // infra attachment untouched
    }

    [Fact]
    public async Task Removing_a_missing_network_is_a_no_op()
    {
        var rig = new Rig();
        await rig.Networks.RemoveNetworkAsync(Rig.A, default);
        Assert.Empty(rig.Mutations);
    }

    [Fact]
    public async Task A_network_with_a_tenant_container_still_attached_is_not_removed()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);
        rig.Docker.AddContainer("tenant-a", running: true);
        rig.Docker.Networks[Tenant(Rig.A)].Endpoints["tenant-a"] = "172.31.1.9";
        await rig.Networks.AttachCaddyAsync(Rig.A, default);

        var ex = await Assert.ThrowsAsync<NetworkInUseException>(() => rig.Networks.RemoveNetworkAsync(Rig.A, default));

        Assert.Contains("tenant-a", ex.Message);
        Assert.Contains(Tenant(Rig.A), rig.Docker.Networks.Keys);
        Assert.True(rig.Docker.IsAttached(Tenant(Rig.A), Rig.CaddyName));   // not even detached: nothing changed
    }

    [Fact]
    public async Task A_failed_delete_is_reported_not_swallowed_and_the_network_stays_for_reconciliation()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);
        rig.Docker.Faults["DeleteNetworkAsync"] = new InvalidOperationException("daemon error");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Networks.RemoveNetworkAsync(Rig.A, default));

        Assert.Contains(Tenant(Rig.A), rig.Docker.Networks.Keys);
        Assert.Equal("true", rig.Docker.Networks[Tenant(Rig.A)].Labels[TenantNaming.ManagedLabel]);   // still discoverable
    }

    [Fact]
    public async Task A_failed_detach_stops_the_removal()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);
        await rig.Networks.AttachCaddyAsync(Rig.A, default);
        rig.Docker.Faults["DisconnectNetworkAsync"] = new InvalidOperationException("cannot disconnect");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Networks.RemoveNetworkAsync(Rig.A, default));

        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Networks.Delete"));
    }

    [Fact]
    public async Task Removing_one_tenants_network_leaves_the_other_tenant_and_the_infra_attachment_alone()
    {
        var rig = new Rig();
        foreach (var id in new[] { Rig.A, Rig.B })
        {
            await rig.Networks.EnsureNetworkAsync(id, default);
            await rig.Networks.AttachCaddyAsync(id, default);
        }

        await rig.Networks.RemoveNetworkAsync(Rig.A, default);

        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
        Assert.True(rig.Docker.IsAttached(Tenant(Rig.B), Rig.CaddyName));
        Assert.True(rig.Docker.IsAttached("awid-deploy_infra-net", Rig.CaddyName));
    }

    // Recovery (Caddy recreated, interrupted teardown, stale networks) is the RuntimeReconciler's job and is tested in RuntimeReconcilerTests;
    // the ungated, lock-unaware network reconciliation that used to live here was removed in Stage 1.2 (it could attach Caddy without a firewall check).
}
