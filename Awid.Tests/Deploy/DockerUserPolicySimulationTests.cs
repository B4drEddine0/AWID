using System.Net;
using System.Runtime.CompilerServices;

namespace Awid.Tests.Deploy;

/// <summary>
/// Evaluates single packets against the REAL rule files (deploy-vm/firewall/docker-user.v4.rules / .v6.rules) with a small
/// first-match-wins interpreter of the iptables subset those files use, and asserts the verdict of the DOCKER-USER chain.
///
/// WHAT THIS PROVES: given the rules as written, a packet with those attributes (in/out interface, destination, protocol,
/// port, conntrack states, "bridged" flag) is ACCEPTed, DROPped, or RETURNed to Docker's own chains. That is the order and
/// logic of the policy: e.g. that tenant A -> tenant B is dropped, that same-bridge traffic is not, that Caddy's path to
/// the Deploy API and PostgreSQL is accepted, that DNS to the Wire Server survives. The interpreter throws on any token it
/// does not understand, so a rule edit that uses new syntax cannot silently pass.
///
/// WHAT THIS DOES NOT PROVE (needs the Linux host - docs/deploy-vm-setup.md section 7, checks (l)-(o)):
///  - that the kernel/iptables-nft really match "-m physdev ! --physdev-is-bridged" the way the interpreter assumes
///    (routed vs bridged), or that the module loads;
///  - that the packets Docker 29 produces have the interface names / conntrack states modelled here;
///  - what Docker's own chains do with a packet that DOCKER-USER RETURNs (that is Docker's behaviour, not this repo's);
///  - that the rules are actually installed in the live kernel and hit in this order.
/// A pass here is a statement about the file, not about the host.
/// </summary>
public sealed class DockerUserPolicySimulationTests
{
    private const string V4File = "deploy-vm/firewall/docker-user.v4.rules";
    private const string V6File = "deploy-vm/firewall/docker-user.v6.rules";

    private const string TenantA = "deploy-aaaa1111";
    private const string TenantB = "deploy-bbbb2222";
    private const string Infra = "awid-infra";
    private const string Nic = "eth0";

    // ---- a minimal iptables interpreter ------------------------------------------------------------------------------

    private enum Verdict { Accept, Drop, Return }

    private sealed record Packet(
        string In, string Out, string Dst, string Proto = "tcp", int? DPort = null,
        string[]? States = null, bool Bridged = false)
    {
        public string[] CtStates => States ?? ["NEW"];
    }

    private static List<string> RulesOf(string relativePath, [CallerFilePath] string thisFile = "")
    {
        var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));
        return File.ReadAllText(path).Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Trim()).Where(l => l.StartsWith("-A DOCKER-USER ", StringComparison.Ordinal)).ToList();
    }

    private static bool InterfaceMatches(string pattern, string name) =>
        pattern.EndsWith('+') ? name.StartsWith(pattern[..^1], StringComparison.Ordinal) : name == pattern;

    private static bool InCidr(string cidr, string address)
    {
        var parts = cidr.Split('/');
        var net = IPAddress.Parse(parts[0]).GetAddressBytes();
        var addr = IPAddress.Parse(address).GetAddressBytes();
        if (net.Length != addr.Length) return false;   // an IPv4 rule never matches an IPv6 destination and vice versa
        var bits = parts.Length == 2 ? int.Parse(parts[1]) : net.Length * 8;
        for (var i = 0; i < bits; i++)
        {
            var mask = 0x80 >> (i % 8);
            if ((net[i / 8] & mask) != (addr[i / 8] & mask)) return false;
        }
        return true;
    }

    private static Verdict Evaluate(IEnumerable<string> rules, Packet p)
    {
        foreach (var rule in rules)
        {
            var t = rule.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var matches = true;
            var negate = false;
            string? proto = null;
            Verdict? target = null;

            bool Apply(bool value)
            {
                var result = negate ? !value : value;
                negate = false;
                return result;
            }

            for (var i = 0; i < t.Length; i++)
            {
                switch (t[i])
                {
                    case "-A": i++; break;                                  // chain name
                    case "!": negate = true; break;
                    case "-m": i++; break;                                  // module name: conntrack / multiport / physdev
                    case "-i": matches &= Apply(InterfaceMatches(t[++i], p.In)); break;
                    case "-o": matches &= Apply(InterfaceMatches(t[++i], p.Out)); break;
                    case "-d": matches &= Apply(InCidr(t[++i], p.Dst)); break;
                    case "-p": proto = t[++i]; matches &= Apply(p.Proto == proto); break;
                    case "--dport": matches &= Apply(p.DPort == int.Parse(t[++i])); break;
                    case "--dports": matches &= Apply(p.DPort is { } d && t[++i].Split(',').Select(int.Parse).Contains(d)); break;
                    case "--ctstate": matches &= Apply(t[++i].Split(',').Any(s => p.CtStates.Contains(s))); break;
                    case "--physdev-is-bridged": matches &= Apply(p.Bridged); break;
                    case "-j":
                        target = t[++i] switch
                        {
                            "ACCEPT" => Verdict.Accept,
                            "DROP" => Verdict.Drop,
                            "RETURN" => Verdict.Return,
                            var other => throw new NotSupportedException($"target '{other}' in: {rule}"),
                        };
                        break;
                    default: throw new NotSupportedException($"token '{t[i]}' in: {rule}");
                }
            }

            if (target is null) throw new NotSupportedException($"rule without -j: {rule}");
            if (matches) return target.Value;
        }
        return Verdict.Return;   // end of the chain also returns to Docker's FORWARD processing
    }

    private static readonly List<string> V4 = RulesOf(V4File);
    private static readonly List<string> V6 = RulesOf(V6File);

    private static void Expect(Verdict expected, Packet packet, List<string>? rules = null) =>
        Assert.Equal(expected, Evaluate(rules ?? V4, packet));

    // ---- the interpreter itself ---------------------------------------------------------------------------------------

    [Fact]
    public void Interpreter_applies_first_match_wins_negation_wildcards_and_conntrack_states()
    {
        List<string> rules =
        [
            "-A DOCKER-USER -d 10.0.0.0/8 ! -o deploy-+ -j DROP",
            "-A DOCKER-USER -p tcp -m multiport --dports 80,443 -j ACCEPT",
            "-A DOCKER-USER -m conntrack --ctstate DNAT -j ACCEPT",
            "-A DOCKER-USER -j RETURN",
        ];

        Expect(Verdict.Drop, new Packet(TenantA, Nic, "10.1.2.3"), rules);
        Expect(Verdict.Return, new Packet(TenantA, TenantB, "10.1.2.3", DPort: 22), rules);      // negated -o matches
        Expect(Verdict.Accept, new Packet(TenantA, TenantB, "10.1.2.3", DPort: 443), rules);     // multiport
        Expect(Verdict.Accept, new Packet(Nic, Nic, "8.8.8.8", "udp", 53, ["NEW", "DNAT"]), rules);
        Expect(Verdict.Return, new Packet(Nic, Nic, "8.8.8.8", "udp", 53), rules);
        Assert.Throws<NotSupportedException>(() => Evaluate(["-A DOCKER-USER --frobnicate -j DROP"], new Packet(Nic, Nic, "1.1.1.1")));
    }

    // ---- tenant <-> tenant -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("tcp", 8080)]
    [InlineData("tcp", 22)]
    [InlineData("udp", 5353)]
    [InlineData("icmp", null)]
    public void V4_a_new_routed_connection_from_one_tenant_bridge_to_another_is_dropped(string proto, int? port)
    {
        Expect(Verdict.Drop, new Packet(TenantA, TenantB, "172.31.2.5", proto, port));
        Expect(Verdict.Drop, new Packet(TenantB, TenantA, "172.31.1.5", proto, port));
    }

    [Theory]
    [InlineData("deploy-00000000", "deploy-ffffffff")]
    [InlineData("deploy-0a1b2c3d", "deploy-0a1b2c3e")]
    [InlineData("deploy-a", "deploy-b")]
    public void V4_tenant_isolation_holds_for_any_pair_of_deploy_bridge_names(string from, string to)
    {
        Expect(Verdict.Drop, new Packet(from, to, "172.31.7.9", DPort: 8080));
    }

    [Fact]
    public void V4_a_tenant_reaching_another_tenants_host_published_port_is_dropped()
    {
        // Docker allows this on purpose in 29.x ("containers can now access ports published to host addresses by containers
        // in other networks"). The packet leaves the host DNAT'd to the sibling's address, so it carries state DNAT and is
        // addressed to a 172.31.x container. It must not be admitted by the public-ingress exception (that is -o awid-infra).
        Expect(Verdict.Drop, new Packet(TenantA, TenantB, "172.31.2.5", DPort: 8080, States: ["NEW", "DNAT"]));
    }

    [Fact]
    public void V4_traffic_switched_inside_one_tenant_bridge_is_not_dropped_by_the_policy()
    {
        // Two containers of the SAME deployment (br_netfilter hands the bridged frame to this chain with in == out).
        // RETURN = left to Docker's own rules (ICC), which is where the within-tenant policy belongs.
        Expect(Verdict.Return, new Packet(TenantA, TenantA, "172.31.1.5", DPort: 8080, Bridged: true));
        Expect(Verdict.Return, new Packet(TenantA, TenantA, "172.31.1.5", "udp", 5353, Bridged: true));
    }

    [Fact]
    public void V4_caddy_attached_to_a_tenant_network_still_reaches_the_app_and_the_app_replies()
    {
        // Caddy -> app is same-bridge on the tenant's own network; the reply is ESTABLISHED.
        Expect(Verdict.Return, new Packet(TenantA, TenantA, "172.31.1.5", DPort: 3000, Bridged: true));
        Expect(Verdict.Accept, new Packet(TenantA, TenantA, "172.31.1.2", DPort: null, States: ["ESTABLISHED"], Bridged: true));
    }

    [Fact]
    public void V4_replies_on_an_already_established_connection_are_accepted_before_any_drop()
    {
        Expect(Verdict.Accept, new Packet(Nic, Infra, "172.30.0.2", DPort: null, States: ["ESTABLISHED"]));
        Expect(Verdict.Accept, new Packet(Nic, TenantA, "172.31.1.5", DPort: null, States: ["RELATED"]));
    }

    [Fact]
    public void The_physdev_qualifier_is_what_keeps_same_network_traffic_working_negative_control()
    {
        var naive = V4.Select(r => r.Contains("--physdev-is-bridged", StringComparison.Ordinal)
            ? "-A DOCKER-USER -i deploy-+ -o deploy-+ -j DROP" : r).ToList();

        // Without the qualifier the very same-network traffic of one deployment is dropped (the host positive control would fail).
        Expect(Verdict.Drop, new Packet(TenantA, TenantA, "172.31.1.5", DPort: 8080, Bridged: true), naive);
        Expect(Verdict.Return, new Packet(TenantA, TenantA, "172.31.1.5", DPort: 8080, Bridged: true));
    }

    [Fact]
    public void Without_the_explicit_rule_cross_tenant_traffic_would_rely_on_Docker_alone_negative_control()
    {
        var without = V4.Where(r => !r.Contains("--physdev-is-bridged", StringComparison.Ordinal)).ToList();

        // The state before this change: DOCKER-USER let tenant -> tenant through (RETURN), leaving only Docker's chains.
        Expect(Verdict.Return, new Packet(TenantA, TenantB, "172.31.2.5", DPort: 8080), without);
        Expect(Verdict.Drop, new Packet(TenantA, TenantB, "172.31.2.5", DPort: 8080));
    }

    [Fact]
    public void The_tenant_isolation_drops_are_the_first_rules_so_no_accept_can_admit_or_hide_them()
    {
        Assert.Contains("--physdev-is-bridged", V4[0]);
        Assert.Contains("--physdev-is-bridged", V6[0]);
        Assert.All(V4.Take(3), r => Assert.EndsWith("-j DROP", r, StringComparison.Ordinal));
        Assert.All(V6.Take(3), r => Assert.EndsWith("-j DROP", r, StringComparison.Ordinal));
    }

    [Fact]
    public void V4_an_already_established_cross_tenant_flow_is_cut_in_both_directions()
    {
        // Conntrack entries outlive a rule reload. A flow admitted while the rule was absent (before the first install, or
        // by Docker under a lifted gateway mode) must not keep matching "ESTABLISHED,RELATED -j ACCEPT".
        Expect(Verdict.Drop, new Packet(TenantA, TenantB, "172.31.2.5", DPort: null, States: ["ESTABLISHED"]));
        Expect(Verdict.Drop, new Packet(TenantB, TenantA, "172.31.1.5", DPort: null, States: ["ESTABLISHED"]));
        Expect(Verdict.Drop, new Packet(TenantA, TenantB, "172.31.2.5", "icmp", null, ["RELATED"]));
    }

    [Fact]
    public void V6_an_already_established_cross_tenant_flow_is_cut_in_both_directions()
    {
        Expect(Verdict.Drop, new Packet(TenantA, TenantB, "2001:db8:2::5", DPort: null, States: ["ESTABLISHED"]), V6);
        Expect(Verdict.Drop, new Packet(TenantB, TenantA, "2001:db8:1::5", DPort: null, States: ["ESTABLISHED"]), V6);
    }

    [Fact]
    public void V4_established_traffic_inside_one_tenant_bridge_and_through_the_edges_is_still_accepted()
    {
        // The rule moved above the conntrack accept must not disturb any legitimate reply.
        Expect(Verdict.Accept, new Packet(TenantA, TenantA, "172.31.1.5", DPort: null, States: ["ESTABLISHED"], Bridged: true));
        Expect(Verdict.Accept, new Packet(Nic, Infra, "172.30.0.2", DPort: null, States: ["ESTABLISHED"]));   // ACME / Core API replies
        Expect(Verdict.Accept, new Packet(Nic, TenantA, "172.31.1.5", DPort: null, States: ["ESTABLISHED"])); // tenant egress replies
        Expect(Verdict.Accept, new Packet(Infra, Infra, "172.30.0.3", DPort: null, States: ["ESTABLISHED"], Bridged: true));
    }

    [Fact]
    public void The_original_order_let_an_established_cross_tenant_flow_through_negative_control()
    {
        // The previous placement: all three isolation drops behind the conntrack accept and the infra-net accept.
        var oldOrder = V4.Skip(3).ToList();
        oldOrder.InsertRange(oldOrder.IndexOf("-A DOCKER-USER -i awid-infra -o awid-infra -j ACCEPT") + 1, [V4[1], V4[2], V4[0]]);
        Assert.Equal(V4[0], oldOrder[oldOrder.IndexOf(V4[2]) + 1]);   // the construction really is "... infra drops, then physdev"

        Expect(Verdict.Accept, new Packet(TenantA, TenantB, "172.31.2.5", DPort: null, States: ["ESTABLISHED"]), oldOrder);
        Expect(Verdict.Drop, new Packet(TenantA, TenantB, "172.31.2.5", DPort: null, States: ["ESTABLISHED"]));
    }

    // ---- established flows across the tenant <-> infra boundary ---------------------------------------------------------

    [Theory]
    [InlineData("ESTABLISHED")]
    [InlineData("RELATED")]
    public void V4_an_already_established_tenant_to_infra_flow_is_cut_in_both_directions(string state)
    {
        // tenant -> infra (e.g. a connection to PostgreSQL that pre-dates the policy) and its replies infra -> tenant.
        Expect(Verdict.Drop, new Packet(TenantA, Infra, "172.30.0.3", DPort: null, States: [state]));
        Expect(Verdict.Drop, new Packet(Infra, TenantA, "172.31.1.5", DPort: null, States: [state]));
        Expect(Verdict.Drop, new Packet(TenantB, Infra, "172.30.0.2", "icmp", null, [state]));
    }

    [Theory]
    [InlineData("ESTABLISHED")]
    [InlineData("RELATED")]
    public void V6_an_already_established_tenant_to_infra_flow_is_cut_in_both_directions(string state)
    {
        Expect(Verdict.Drop, new Packet(TenantA, Infra, "2001:db8:ffff::3", DPort: null, States: [state]), V6);
        Expect(Verdict.Drop, new Packet(Infra, TenantA, "2001:db8:1::5", DPort: null, States: [state]), V6);
    }

    [Fact]
    public void V4_every_documented_established_flow_is_still_accepted_after_the_isolation_drops_moved_up()
    {
        // Public ingress: request DNAT'd to Caddy, reply leaves awid-infra towards the NIC.
        Expect(Verdict.Accept, new Packet(Nic, Infra, "172.30.0.2", DPort: null, States: ["ESTABLISHED"]));
        Expect(Verdict.Accept, new Packet(Infra, Nic, "203.0.113.9", DPort: null, States: ["ESTABLISHED"]));
        // Caddy/Deploy API egress (ACME, Core API) and its replies.
        Expect(Verdict.Return, new Packet(Infra, Nic, "93.184.216.34", DPort: 443));
        Expect(Verdict.Accept, new Packet(Nic, Infra, "172.30.0.3", DPort: null, States: ["ESTABLISHED"]));
        // Caddy -> Deploy API -> PostgreSQL, both directions, on awid-infra.
        Expect(Verdict.Accept, new Packet(Infra, Infra, "172.30.0.2", DPort: null, States: ["ESTABLISHED"], Bridged: true));
        Expect(Verdict.Accept, new Packet(Infra, Infra, "172.30.0.3", DPort: null, States: ["ESTABLISHED"], Bridged: true));
        // Caddy -> app and the app's reply on the tenant's own bridge (Caddy is attached to it).
        Expect(Verdict.Accept, new Packet(TenantA, TenantA, "172.31.1.5", DPort: null, States: ["ESTABLISHED"], Bridged: true));
        Expect(Verdict.Accept, new Packet(TenantA, TenantA, "172.31.1.2", DPort: null, States: ["ESTABLISHED"], Bridged: true));
        // Tenant egress and replies (internet, Wire Server DNS).
        Expect(Verdict.Return, new Packet(TenantA, Nic, "93.184.216.34", DPort: 443));
        Expect(Verdict.Accept, new Packet(Nic, TenantA, "172.31.1.5", DPort: null, States: ["ESTABLISHED"]));
        Expect(Verdict.Accept, new Packet(Nic, TenantA, "172.31.1.5", "udp", null, ["ESTABLISHED"]));
    }

    [Fact]
    public void The_tenant_to_infra_drops_behind_the_conntrack_accept_let_an_established_flow_through_negative_control()
    {
        var behind = V4.Where((_, i) => i is not (1 or 2)).ToList();
        // Previous placement: right after the infra-net-internal accept.
        var at = behind.IndexOf("-A DOCKER-USER -i awid-infra -o awid-infra -j ACCEPT") + 1;
        behind.InsertRange(at, [V4[1], V4[2]]);

        Expect(Verdict.Accept, new Packet(TenantA, Infra, "172.30.0.3", DPort: null, States: ["ESTABLISHED"]), behind);
        Expect(Verdict.Accept, new Packet(Infra, TenantA, "172.31.1.5", DPort: null, States: ["ESTABLISHED"]), behind);
        Expect(Verdict.Drop, new Packet(TenantA, Infra, "172.30.0.3", DPort: null, States: ["ESTABLISHED"]));
    }

    [Fact]
    public void Known_gap_traffic_into_a_tenant_bridge_from_a_non_awid_bridge_is_left_to_Docker()
    {
        // KNOWN, NOT CHANGED HERE: rule "-d 172.16.0.0/12 ! -o deploy-+" exempts anything leaving through a tenant bridge, and
        // no rule names "an arbitrary other bridge -> tenant". A container on docker0 or an ad-hoc br-* network is therefore
        // not stopped by DOCKER-USER (Docker's own per-bridge DROP still applies). AWID runs no containers there; a host check
        // and an operational rule ("no other Docker networks on the Deploy VM") cover it. See the runbook, check (o).
        Expect(Verdict.Return, new Packet("docker0", TenantA, "172.31.1.5", DPort: 8080));
        Expect(Verdict.Return, new Packet("br-0123456789ab", TenantA, "172.31.1.5", DPort: 8080));
    }

    // ---- infrastructure reachability and isolation --------------------------------------------------------------------

    [Theory]
    [InlineData("172.30.0.2", 9090)]   // Caddy -> Deploy API
    [InlineData("172.30.0.3", 5432)]   // Deploy API -> PostgreSQL
    public void V4_infra_net_internal_traffic_is_accepted(string dst, int port)
    {
        Expect(Verdict.Accept, new Packet(Infra, Infra, dst, DPort: port, Bridged: true));
    }

    [Theory]
    [InlineData("172.30.0.2", 9090)]
    [InlineData("172.30.0.3", 5432)]
    [InlineData("172.30.0.1", 22)]
    public void V4_a_tenant_cannot_open_a_connection_to_infra_net(string dst, int port)
    {
        Expect(Verdict.Drop, new Packet(TenantA, Infra, dst, DPort: port));
        // Not even by posing as public ingress: the 80/443 DNAT exception must not admit a tenant.
        Expect(Verdict.Drop, new Packet(TenantA, Infra, dst, DPort: 443, States: ["NEW", "DNAT"]));
    }

    [Fact]
    public void V4_infra_net_cannot_open_a_connection_into_a_tenant_bridge()
    {
        Expect(Verdict.Drop, new Packet(Infra, TenantA, "172.31.1.5", DPort: 3000));
    }

    [Theory]
    [InlineData(80)]
    [InlineData(443)]
    public void V4_public_ingress_reaches_caddy_on_80_and_443_only(int port)
    {
        Expect(Verdict.Accept, new Packet(Nic, Infra, "172.30.0.2", DPort: port, States: ["NEW", "DNAT"]));
    }

    [Theory]
    [InlineData(9090)]
    [InlineData(5432)]
    [InlineData(2019)]
    [InlineData(8443)]
    public void V4_no_other_port_is_reachable_from_outside_into_infra_net(int port)
    {
        Expect(Verdict.Drop, new Packet(Nic, Infra, "172.30.0.2", DPort: port, States: ["NEW", "DNAT"]));
    }

    [Fact]
    public void V4_direct_routing_to_a_container_address_without_dnat_is_dropped()
    {
        Expect(Verdict.Drop, new Packet(Nic, Infra, "172.30.0.2", DPort: 443));
    }

    [Fact]
    public void V4_caddy_and_the_deploy_api_can_still_reach_the_internet()
    {
        Expect(Verdict.Return, new Packet(Infra, Nic, "93.184.216.34", DPort: 443));          // ACME, Core API
        Expect(Verdict.Accept, new Packet(Nic, Infra, "172.30.0.2", DPort: null, States: ["ESTABLISHED"]));
    }

    // ---- existing egress policy preserved ---------------------------------------------------------------------------

    [Fact]
    public void V4_a_tenant_can_reach_the_internet_and_resolve_names()
    {
        Expect(Verdict.Return, new Packet(TenantA, Nic, "93.184.216.34", DPort: 443));
        Expect(Verdict.Return, new Packet(TenantA, Nic, "93.184.216.34", DPort: 80));
        Expect(Verdict.Accept, new Packet(TenantA, Nic, "168.63.129.16", "udp", 53));
        Expect(Verdict.Accept, new Packet(TenantA, Nic, "168.63.129.16", "tcp", 53));
    }

    [Theory]
    [InlineData("169.254.169.254", 80)]
    [InlineData("169.254.1.1", 80)]
    [InlineData("168.63.129.16", 80)]      // Wire Server, anything but port 53
    [InlineData("168.63.129.16", 32526)]
    [InlineData("10.0.0.4", 22)]
    [InlineData("192.168.1.10", 443)]
    [InlineData("127.0.0.1", 9090)]
    [InlineData("93.184.216.34", 25)]
    [InlineData("93.184.216.34", 465)]
    [InlineData("93.184.216.34", 587)]
    [InlineData("93.184.216.34", 2019)]
    [InlineData("93.184.216.34", 2375)]
    [InlineData("93.184.216.34", 2376)]
    public void V4_a_tenant_cannot_reach_metadata_wire_server_private_ranges_mail_or_management_ports(string dst, int port)
    {
        Expect(Verdict.Drop, new Packet(TenantA, Nic, dst, DPort: port));
    }

    [Fact]
    public void V4_a_tenant_cannot_reach_another_docker_network_by_address()
    {
        Expect(Verdict.Drop, new Packet(TenantA, "docker0", "172.17.0.2", DPort: 80));
        Expect(Verdict.Drop, new Packet(TenantA, "br-0123456789ab", "172.20.0.2", DPort: 80));
    }

    // ---- IPv6 ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void V6_a_routed_connection_between_tenant_bridges_is_dropped_whatever_the_prefix()
    {
        Expect(Verdict.Drop, new Packet(TenantA, TenantB, "fd00:1::5", DPort: 8080), V6);
        Expect(Verdict.Drop, new Packet(TenantA, TenantB, "2001:db8:1::5", DPort: 8080), V6);   // a globally routable prefix
    }

    [Fact]
    public void V6_traffic_switched_inside_one_tenant_bridge_is_left_to_Docker()
    {
        Expect(Verdict.Return, new Packet(TenantA, TenantA, "2001:db8:1::5", DPort: 8080, Bridged: true), V6);
    }

    [Fact]
    public void V6_tenant_and_infra_net_are_isolated_by_interface_whatever_the_prefix()
    {
        Expect(Verdict.Drop, new Packet(TenantA, Infra, "2001:db8:ffff::2", DPort: 9090), V6);
        Expect(Verdict.Drop, new Packet(Infra, TenantA, "2001:db8:1::5", DPort: 3000), V6);
    }

    [Fact]
    public void V6_replies_are_accepted_and_link_local_ula_and_smtp_stay_blocked_while_the_internet_is_open()
    {
        Expect(Verdict.Accept, new Packet(Nic, TenantA, "2001:db8:1::5", DPort: null, States: ["ESTABLISHED"]), V6);
        Expect(Verdict.Drop, new Packet(TenantA, Nic, "fe80::1", DPort: 80), V6);
        Expect(Verdict.Drop, new Packet(TenantA, Nic, "fd12:3456::1", DPort: 80), V6);
        Expect(Verdict.Drop, new Packet(TenantA, Nic, "2606:4700::1111", DPort: 25), V6);
        Expect(Verdict.Return, new Packet(TenantA, Nic, "2606:4700::1111", DPort: 443), V6);
    }

    [Fact]
    public void An_ipv4_rule_never_matches_an_ipv6_destination_in_the_interpreter()
    {
        Assert.False(InCidr("10.0.0.0/8", "::ffff:10.1.2.3"));
        Assert.False(InCidr("fc00::/7", "10.1.2.3"));
    }

    // ---- M1: Caddy attached to the tenant bridge, bridge naming, ICC, and the Caddy access boundary ----------------------------------

    private const string CaddyOnA = "172.31.1.2";
    private const string AppOnA = "172.31.1.3";

    [Fact]
    public void Caddy_to_tenant_and_tenant_to_caddy_traffic_on_the_tenants_own_bridge_is_left_to_docker_whether_or_not_br_netfilter_shows_it_to_the_chain()
    {
        // With br_netfilter loaded (it is, on the Deploy VM, since the physdev rule was installed) same-bridge frames reach DOCKER-USER
        // with in == out == the tenant bridge and are "bridged". They must not be dropped: rule 1 skips them, rule 7 excludes -o deploy-+.
        Expect(Verdict.Return, new Packet(TenantA, TenantA, AppOnA, DPort: 8080, Bridged: true));     // Caddy -> app (new connection)
        Expect(Verdict.Return, new Packet(TenantA, TenantA, CaddyOnA, DPort: 443, Bridged: true));    // app -> Caddy (a public route)
        Expect(Verdict.Accept, new Packet(TenantA, TenantA, AppOnA, DPort: 8080, States: ["ESTABLISHED"], Bridged: true));
    }

    [Fact]
    public void Control_with_dockers_default_bridge_name_the_tenant_rules_do_not_match_and_caddy_to_tenant_traffic_is_dropped_by_the_private_range_rule()
    {
        // The failure the bridge-name contract prevents (gap G1): a network created without com.docker.network.bridge.name gets br-<id>.
        const string DefaultBridge = "br-0123456789ab";
        Expect(Verdict.Drop, new Packet(DefaultBridge, DefaultBridge, AppOnA, DPort: 8080, Bridged: true));   // rule 7: -d 172.16.0.0/12 ! -o deploy-+
        // and the explicit isolation rules (0 / 0b) never even apply to it:
        Assert.NotEqual(Verdict.Drop, Evaluate(V4.Take(3), new Packet(DefaultBridge, "br-ba9876543210", "172.31.9.9", DPort: 8080)));
    }

    [Fact]
    public void Control_enable_icc_false_would_cut_caddy_off_from_the_tenant_once_br_netfilter_shows_same_bridge_frames_to_iptables()
    {
        // MODEL of moby docker-v29.0.0 iptabler/network.go (read from source, NOT verified on the host): ICC=false adds, in DOCKER-FORWARD,
        //   -i <br> -o <br> -j DROP   and   -i <br> ! -o <br> -j ACCEPT ;  ICC enabled adds   -i <br> -j ACCEPT.
        List<string> iccFalse = [$"-A DOCKER-FORWARD -i {TenantA} -o {TenantA} -j DROP", $"-A DOCKER-FORWARD -i {TenantA} ! -o {TenantA} -j ACCEPT"];
        List<string> iccTrue = [$"-A DOCKER-FORWARD -i {TenantA} -j ACCEPT"];
        var caddyToApp = new Packet(TenantA, TenantA, AppOnA, DPort: 8080, Bridged: true);
        var egress = new Packet(TenantA, Nic, "93.184.216.34", DPort: 443);

        Assert.Equal(Verdict.Drop, Evaluate(iccFalse, caddyToApp));    // why NetworkManager creates the network with enable_icc=true
        Assert.Equal(Verdict.Accept, Evaluate(iccFalse, egress));      // egress is unaffected, which is why this is easy to miss
        Assert.Equal(Verdict.Accept, Evaluate(iccTrue, caddyToApp));
    }

    [Theory]
    [InlineData(2019)]
    [InlineData(2375)]
    [InlineData(2376)]
    [InlineData(25)]
    public void A_tenant_cannot_reach_caddys_admin_port_or_the_docker_api_even_on_its_own_bridge(int port)
    {
        // Caddy's admin API is a Unix socket and listens on no TCP port; these rules are defence in depth, and they apply to
        // bridged same-bridge traffic too.
        Expect(Verdict.Drop, new Packet(TenantA, TenantA, CaddyOnA, DPort: port, Bridged: true));
    }

    [Theory]
    [InlineData(80)]
    [InlineData(443)]
    public void A_tenant_can_reach_caddys_public_listeners_on_its_own_bridge_by_decision_D3_and_nothing_private_is_routed_there(int port)
    {
        // D3: tenants may reach public Caddy routes. What makes that safe is not the network: it is that Caddy serves nothing private
        // on 80/443 (deploy-vm/Caddyfile, CaddyBoundaryTests) and that route hostnames cannot claim an AWID name (CaddyClientTests).
        Expect(Verdict.Return, new Packet(TenantA, TenantA, CaddyOnA, DPort: port, Bridged: true));
    }

    [Theory]
    [InlineData("172.30.0.2", 80)]     // Caddy's address on awid-infra
    [InlineData("172.30.0.2", 443)]
    [InlineData("172.30.0.2", 2019)]
    [InlineData("172.30.0.3", 5432)]   // PostgreSQL
    [InlineData("172.30.0.4", 9090)]   // the Deploy API
    public void A_tenant_cannot_reach_awid_infra_addresses_at_all_not_even_caddys_other_address(string address, int port) =>
        Expect(Verdict.Drop, new Packet(TenantA, Infra, address, DPort: port));

    [Fact]
    public void A_tenant_reaching_its_own_public_hostname_via_the_host_nat_is_dropped_the_documented_hairpin_consequence()
    {
        // The host's public address DNATs 80/443 to Caddy on awid-infra; from a tenant bridge that is tenant -> infra and is dropped (rule 0b).
        Expect(Verdict.Drop, new Packet(TenantA, Infra, "172.30.0.2", DPort: 443, States: ["NEW", "DNAT"]));
    }

    [Fact]
    public void Two_tenants_each_with_caddy_attached_still_cannot_reach_each_other()
    {
        // Caddy is multi-homed on both tenant bridges, but it does not forward (no ip_forward in its namespace); the host rules also drop
        // anything routed A -> B, including towards Caddy's address on B.
        Expect(Verdict.Drop, new Packet(TenantA, TenantB, "172.31.2.2", DPort: 443));       // A -> Caddy's address on B's bridge
        Expect(Verdict.Drop, new Packet(TenantA, TenantB, "172.31.2.3", DPort: 8080));      // A -> B's app
        Expect(Verdict.Drop, new Packet(TenantB, TenantA, AppOnA, DPort: 8080));
        Expect(Verdict.Drop, new Packet(TenantA, TenantB, "172.31.2.3", DPort: 8080, States: ["ESTABLISHED"]));   // even a stale established flow
    }
}
