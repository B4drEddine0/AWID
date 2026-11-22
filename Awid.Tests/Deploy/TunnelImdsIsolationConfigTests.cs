using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Awid.Tests.Deploy;

/// <summary>
/// STATIC checks of the PROPOSED Tunnel VM IMDS isolation (deploy/imds-isolation/*) against deploy/docker-compose.yml. They read
/// files; they do not run iptables, Docker or systemd. The real-kernel behaviour (rule order and packet flow on Docker 29 /
/// iptables-nft, boot ordering, forged source addresses, IPAM, Caddy without NET_RAW) is proven by
/// deploy/imds-isolation/tests/run-tests.sh inside a disposable VM.
///
/// What these tests guard that the kernel tests cannot: the address contract. The allow rule names the Gateway's address as a literal;
/// compose pins that address. If either moves alone, the Gateway loses IMDS (fail closed) at best, and at worst the rule names an
/// address another container could end up holding. The two files must change together.
/// </summary>
public sealed class TunnelImdsIsolationConfigTests
{
    private const string V4 = "deploy/imds-isolation/firewall/docker-user.v4.rules";
    private const string V6 = "deploy/imds-isolation/firewall/docker-user.v6.rules";
    private const string Preload = "deploy/imds-isolation/awid-tunnel-firewall-preload.service";
    private const string After = "deploy/imds-isolation/awid-tunnel-firewall.service";
    private const string DropIn = "deploy/imds-isolation/awid-tunnel-docker-dropin.conf";
    private const string Script = "deploy/imds-isolation/tunnel-firewall.sh";
    private const string Compose = "deploy/docker-compose.yml";

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));

    private static string Read(string relativePath) => File.ReadAllText(RepoFile(relativePath)).Replace("\r\n", "\n");

    private static List<string> Rules(string relativePath) =>
        Read(relativePath).Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("-A DOCKER-USER ", StringComparison.Ordinal)).ToList();

    private static List<string> Directives(string relativePath) =>
        Read(relativePath).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();

    private static string GatewayAddressInCompose()
    {
        var m = Regex.Match(Read(Compose), @"(?ms)^\s{2}gateway:\s*$.*?^\s{4}networks:\s*$(?<nets>.*?)(?=^\s{0,4}\S)");
        Assert.True(m.Success, "the gateway service's networks block was not found in deploy/docker-compose.yml");
        var ip = Regex.Match(m.Groups["nets"].Value, @"edge:\s*\{\s*ipv4_address:\s*(?<ip>\d+\.\d+\.\d+\.\d+)\s*\}");
        Assert.True(ip.Success, "the gateway has no static ipv4_address on the edge network");
        return ip.Groups["ip"].Value;
    }

    [Fact]
    public void The_allow_rule_names_exactly_the_address_compose_pins_for_the_gateway()
    {
        var composeIp = GatewayAddressInCompose();
        var allow = Rules(V4).First();
        Assert.Contains($"-s {composeIp}/32", allow);
        Assert.Equal(1, Regex.Matches(string.Join('\n', Rules(V4)), @"-s \d+\.\d+\.\d+\.\d+").Count);
    }

    [Fact]
    public void The_gateway_address_is_inside_the_edge_subnet_that_compose_declares()
    {
        var subnet = Regex.Match(Read(Compose), @"subnet:\s*(?<net>\d+\.\d+\.\d+\.\d+)/(?<len>\d+)");
        Assert.True(subnet.Success);
        Assert.Equal("24", subnet.Groups["len"].Value);
        var net = subnet.Groups["net"].Value.Split('.').Take(3);
        var ip = GatewayAddressInCompose().Split('.').Take(3);
        Assert.Equal(net, ip);
    }

    [Fact]
    public void Rule_order_is_gateway_allow_then_imds_drops_then_wire_server_dns_then_wire_server_drop_then_return()
    {
        var rules = Rules(V4);
        Assert.Equal(7, rules.Count);

        // 1: only the Gateway, only TCP 80, RETURN (not ACCEPT: Docker's own chains must still run), and BEFORE anything stateful.
        Assert.Matches(@"^-A DOCKER-USER -s \d+\.\d+\.\d+\.\d+/32 -d 169\.254\.169\.254/32 -p tcp --dport 80 -j RETURN$", rules[0]);
        // 2-3: everybody else, IMDS and the rest of link-local.
        Assert.Equal("-A DOCKER-USER -d 169.254.169.254/32 -j DROP", rules[1]);
        Assert.Equal("-A DOCKER-USER -d 169.254.0.0/16 -j DROP", rules[2]);
        // 4-6: Wire Server: DNS first, then everything else dropped.
        Assert.Equal("-A DOCKER-USER -d 168.63.129.16/32 -p udp --dport 53 -j RETURN", rules[3]);
        Assert.Equal("-A DOCKER-USER -d 168.63.129.16/32 -p tcp --dport 53 -j RETURN", rules[4]);
        Assert.Equal("-A DOCKER-USER -d 168.63.129.16/32 -j DROP", rules[5]);
        // 7: default.
        Assert.Equal("-A DOCKER-USER -j RETURN", rules[6]);
    }

    [Fact]
    public void No_rule_accepts_traffic_or_trusts_conntrack_ahead_of_the_imds_rules()
    {
        // ACCEPT in DOCKER-USER would skip Docker's own isolation chains; ESTABLISHED,RELATED ahead of the IMDS rules would let a
        // flow of another container that predates the rules survive (proven in flow-tests.sh, "established flow").
        var rules = Rules(V4);
        Assert.DoesNotContain(rules, r => r.EndsWith("-j ACCEPT", StringComparison.Ordinal));
        Assert.DoesNotContain(rules, r => r.Contains("conntrack", StringComparison.Ordinal));
    }

    [Fact]
    public void Each_rule_file_is_one_restore_transaction_that_declares_and_flushes_only_docker_user()
    {
        foreach (var file in new[] { V4, V6 })
        {
            var d = Directives(file);
            Assert.Equal("*filter", d[0]);
            Assert.Equal(":DOCKER-USER - [0:0]", d[1]);
            Assert.Equal("-F DOCKER-USER", d[2]);
            Assert.Equal("COMMIT", d[^1]);
            Assert.Equal(1, d.Count(l => l == "COMMIT"));
            Assert.All(d.Where(l => l.StartsWith('-')), l => Assert.Matches(@"^-(F|A) DOCKER-USER\b", l));
        }
    }

    [Fact]
    public void Preload_runs_before_docker_and_is_never_ordered_after_it()
    {
        var u = Read(Preload);
        Assert.Contains("\nBefore=docker.service", u);
        Assert.DoesNotMatch(@"(?m)^After=.*docker\.service", u);
        Assert.Contains("WantedBy=docker.service", u);
        Assert.DoesNotContain("Requires=docker.service", u);
        Assert.Contains("--noflush", u);
    }

    [Fact]
    public void The_after_docker_unit_and_the_dropin_reapply_the_rules_on_every_docker_start()
    {
        var u = Read(After);
        Assert.Matches(@"(?m)^After=docker\.service$", u);
        Assert.Matches(@"(?m)^Requires=docker\.service$", u);
        Assert.Matches(@"(?m)^PartOf=docker\.service$", u);
        Assert.Equal(2, Regex.Matches(u, @"ExecStart=\S*iptables-restore --noflush|ExecStart=\S*ip6tables-restore --noflush").Count);
        // "--no-block" avoids a deadlock inside docker.service's own start; the leading "-" keeps a failure from failing Docker.
        Assert.Contains("ExecStartPost=-/usr/bin/systemctl --no-block restart awid-tunnel-firewall.service", Read(DropIn));
    }

    [Fact]
    public void Both_units_and_the_script_load_the_same_files_from_the_same_directory()
    {
        foreach (var unit in new[] { Preload, After })
        {
            var u = Read(unit);
            Assert.Contains("/etc/awid-tunnel/firewall/docker-user.v4.rules", u);
            Assert.Contains("/etc/awid-tunnel/firewall/docker-user.v6.rules", u);
        }
        Assert.Contains("RULES_DIR=\"${AWID_TUNNEL_RULES_DIR:-/etc/awid-tunnel/firewall}\"", Read(Script));
    }

    [Fact]
    public void The_script_never_snapshots_the_firewall_with_netfilter_persistent()
    {
        // It would store Docker's generated chains and restore that stale copy at boot, before Docker runs.
        var code = Directives(Script);
        Assert.DoesNotContain(code, l => l.Contains("netfilter-persistent save", StringComparison.Ordinal) || l.Contains("iptables-save >", StringComparison.Ordinal));
        Assert.Contains(code, l => l.Contains("iptables-restore --noflush", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_file_is_marked_proposed_and_not_installed_and_is_read_by_linux_tools_as_LF()
    {
        foreach (var file in new[] { V4, V6, Preload, After, DropIn, Script })
        {
            Assert.Contains("PROPOSED", File.ReadAllText(RepoFile(file)));
            Assert.DoesNotContain('\r', File.ReadAllText(RepoFile(file)));
        }
        var attributes = File.ReadAllText(RepoFile(".gitattributes"));
        Assert.Contains("deploy/imds-isolation/firewall/*.rules text eol=lf", attributes);
        Assert.Contains("deploy/imds-isolation/*.service text eol=lf", attributes);
        Assert.Contains("deploy/imds-isolation/*.conf text eol=lf", attributes);
    }

    // ---- containers that share the Gateway's bridge must not hold NET_RAW ------------------------------------------------------------

    /// <summary>The text of one service in a compose file: from "  name:" to the next two-space key or top-level key.</summary>
    private static string Service(string composeText, string name)
    {
        var m = Regex.Match(composeText, $@"(?ms)^  {Regex.Escape(name)}:\s*$(?<body>.*?)(?=^  \S|^\S|\z)");
        Assert.True(m.Success, $"service {name} not found");
        return m.Groups["body"].Value;
    }

    private static IEnumerable<string> ServicesOnEdge(string composeText)
    {
        var services = Regex.Match(composeText, @"(?ms)^services:\s*$(?<all>.*?)(?=^\S|\z)").Groups["all"].Value;
        foreach (Match m in Regex.Matches(services, @"(?m)^  (?<name>[a-z][a-z0-9_-]*):\s*$"))
        {
            var body = Service(composeText, m.Groups["name"].Value);
            if (Regex.IsMatch(body, @"(?m)^\s{4}networks:\s*\[[^\]]*\bedge\b") || Regex.IsMatch(body, @"(?m)^\s{6}edge:"))
                yield return m.Groups["name"].Value;
        }
    }

    private static readonly Regex DropsNetRaw = new(@"(?m)^\s{4}cap_drop:\s*\[[^\]]*\b(NET_RAW|ALL)\b[^\]]*\]\s*(#.*)?$");

    [Fact]
    public void Caddy_drops_NET_RAW_because_it_shares_the_gateways_bridge()
    {
        // The rule file identifies the Gateway by source address. A root container with NET_RAW can forge that address and poison ARP, so the
        // address is only an identity if nothing else on the bridge holds the capability (the kernel tests in tests/flow-tests.sh show the attack).
        var compose = Read(Compose);

        Assert.Contains("caddy", ServicesOnEdge(compose));
        Assert.Matches(DropsNetRaw, Service(compose, "caddy"));
    }

    [Fact]
    public void Every_service_on_the_edge_bridge_except_the_gateway_drops_NET_RAW()
    {
        var compose = Read(Compose);

        foreach (var name in ServicesOnEdge(compose).Where(n => n != "gateway"))
            Assert.True(DropsNetRaw.IsMatch(Service(compose, name)), $"service '{name}' shares the edge bridge with the Gateway but does not drop NET_RAW");
    }

    [Fact]
    public void No_compose_file_gives_any_container_the_capability_back()
    {
        // cap_add NET_RAW (or ALL), privileged mode or host networking would void the drop, and a Compose override cannot be allowed to do it either.
        foreach (var file in new[] { Compose, "deploy/docker-compose.staging.yml" })
        {
            var text = Read(file);
            Assert.DoesNotMatch(@"(?mi)^\s*cap_add:", text);
            Assert.DoesNotMatch(@"(?mi)^\s*privileged:\s*true", text);
            Assert.DoesNotMatch(@"(?mi)^\s*network_mode:\s*[""']?host", text);
        }
    }

    [Fact]
    public void The_capability_drop_keeps_what_caddy_needs_to_bind_ports_and_the_staging_override_does_not_replace_it()
    {
        var compose = Read(Compose);
        Assert.DoesNotMatch(@"(?m)^\s{4}cap_drop:.*\b(ALL|NET_BIND_SERVICE)\b", Service(compose, "caddy"));   // Caddy binds 80 and 443: dropping ALL would stop it

        // The staging file adds to the Caddy service (entrypoint, volumes, secrets). A key it does not mention keeps its base value when files are merged.
        Assert.DoesNotMatch(@"(?m)^\s{4}cap_drop:", Service(Read("deploy/docker-compose.staging.yml"), "caddy"));
    }
}
