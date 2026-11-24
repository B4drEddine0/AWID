using System.Text.RegularExpressions;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// The Runtime Manager and the host firewall share one naming contract: the firewall matches tenant bridges by kernel
/// interface name (<c>-i deploy-+</c>). These tests pin the Runtime Manager's side of it, and prove the contract is not
/// satisfied by Docker's default <c>br-&lt;id&gt;</c> naming.
/// </summary>
public sealed class TenantNamingTests
{
    [Theory]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public void Deployment_ids_are_32_lowercase_hex_characters(string id) => Assert.True(TenantNaming.IsValidDeploymentId(id));

    [Theory]
    [InlineData("")]
    [InlineData("abc123")]                                  // the old test value: not an ID the Deploy API generates
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]        // upper case
    [InlineData("0123456789abcdef0123456789abcde")]         // 31
    [InlineData("0123456789abcdef0123456789abcdef0")]       // 33
    [InlineData("0123456789abcdef0123456789abcde/")]
    [InlineData("../../etc/passwd")]
    [InlineData("--help")]
    [InlineData("0123456789abcdef0123456789abcde ")]
    [InlineData("0123456789abcdef0123456789abcdef\n")]      // .NET's $ would accept this trailing newline; \z does not
    [InlineData("0123456789abcdef0123456789abcde\n")]
    public void Anything_else_is_rejected(string id)
    {
        Assert.False(TenantNaming.IsValidDeploymentId(id));
        Assert.Throws<ArgumentException>(() => TenantNaming.RequireDeploymentId(id));
        Assert.Throws<ArgumentException>(() => TenantNaming.BridgeName(id));
    }

    [Fact]
    public void Null_id_is_rejected() => Assert.False(TenantNaming.IsValidDeploymentId(null));

    [Fact]
    public void Bridge_name_is_deploy_dash_the_first_8_hex_and_fits_an_interface_name()
    {
        var bridge = TenantNaming.BridgeName("0123456789abcdef0123456789abcdef");

        Assert.Equal("deploy-01234567", bridge);
        Assert.Equal(15, bridge.Length);
        Assert.True(bridge.Length <= TenantNaming.MaxInterfaceNameLength);
        Assert.Matches("^deploy-[0-9a-f]{8}$", bridge);
    }

    [Fact]
    public void Every_bridge_name_is_matched_by_the_firewall_prefix_pattern()
    {
        // The firewall rules say "-i deploy-+": iptables treats a trailing '+' as "any suffix".
        var pattern = Regex.Escape(TenantNaming.BridgePrefix) + ".+";
        foreach (var id in new[] { Rig.A, Rig.B, Rig.C, Rig.CollidesWithA })
            Assert.Matches("^" + pattern + "$", TenantNaming.BridgeName(id));
    }

    [Fact]
    public void Dockers_default_bridge_name_would_not_be_matched_by_the_firewall()
    {
        // Documents the failure this naming prevents: a network created without com.docker.network.bridge.name gets br-<12 hex>.
        Assert.False("br-0123456789ab".StartsWith(TenantNaming.BridgePrefix, StringComparison.Ordinal));
    }

    [Fact]
    public void Network_and_container_names_keep_the_documented_deploy_prefix()
    {
        Assert.Equal($"deploy-{Rig.A}", NetworkManager.NetworkName(Rig.A));
        Assert.Equal($"deploy-{Rig.A}", ContainerManager.ContainerName(Rig.A));
    }

    [Fact]
    public void Two_ids_with_the_same_first_8_hex_share_a_bridge_name()
    {
        // The collision NetworkManager must detect (see NetworkManagerTests).
        Assert.NotEqual(Rig.A, Rig.CollidesWithA);
        Assert.Equal(TenantNaming.BridgeName(Rig.A), TenantNaming.BridgeName(Rig.CollidesWithA));
    }

    [Theory]
    [InlineData("my-app")]
    [InlineData("a")]
    [InlineData("shop2")]
    [InlineData("a-b-c")]
    public void Ordinary_names_are_accepted(string name) => Assert.Null(TenantNaming.DeploymentNameProblem(name));

    [Theory]
    [InlineData("")]
    [InlineData("My-App")]
    [InlineData("my_app")]
    [InlineData("-app")]
    [InlineData("app-")]
    [InlineData("my.app")]
    [InlineData("a b")]
    [InlineData("xn--bcher-kva")]                           // internationalised name
    [InlineData("ab--cd")]
    public void Malformed_names_are_rejected(string name) => Assert.NotNull(TenantNaming.DeploymentNameProblem(name));

    [Fact]
    public void A_name_of_64_characters_is_rejected_and_63_is_accepted()
    {
        Assert.NotNull(TenantNaming.DeploymentNameProblem(new string('a', 64)));
        Assert.Null(TenantNaming.DeploymentNameProblem(new string('a', 63)));
    }

    [Theory]
    [InlineData("deploy")]    // deploy.<domain> is the Deploy API
    [InlineData("admin")]
    [InlineData("api")]
    [InlineData("www")]
    [InlineData("caddy")]
    [InlineData("postgres")]
    [InlineData("registry")]
    [InlineData("metrics")]
    [InlineData("health")]
    [InlineData("docker")]
    [InlineData("runtime")]
    public void Names_of_awid_endpoints_and_infrastructure_cannot_be_claimed_by_a_tenant(string name)
    {
        Assert.Contains(name, TenantNaming.ReservedNames);
        Assert.NotNull(TenantNaming.DeploymentNameProblem(name));
    }
}
