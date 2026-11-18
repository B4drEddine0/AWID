using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Awid.Tests.Deploy;

/// <summary>
/// Host-input protection: tenant bridges may not start a connection to the host itself. DOCKER-USER sits in FORWARD and never
/// sees traffic addressed to the host (the bridge gateway, the host's own addresses); that traffic takes INPUT, where ufw
/// accepts tcp 22, 80 and 443 from every interface. The snippets in deploy-vm/ufw/ put two rules first in ufw's input chain.
///
/// WHAT THIS PROVES: (1) the snippets' content, position and shape (static); (2) given those rules in front of a model of
/// ufw's input chain taken from the live Deploy VM, the verdict for each packet of the traffic matrix, IPv4 and IPv6, with the
/// SAME packets run against the chain WITHOUT the snippet as a control (so every "now dropped" is shown to be a change, and every
/// "unchanged" is shown to be unchanged); (3) negative controls: the matrix fails if the rules are weakened.
///
/// WHAT THIS DOES NOT PROVE: that the real kernel matches "-i deploy+" and "--ctdir REPLY" this way, that ufw loads the
/// snippet in front of its own rules, or that conntrack attributes a packet to REPLY as modelled. deploy-vm/tests/host-input-netns-test.sh
/// runs the same matrix with real traffic and a real iptables in throwaway network namespaces (isolated Linux container, Stage 1);
/// the Deploy VM itself is checked by the verifier unit after the M1 install.
/// </summary>
public sealed class HostInputPolicyTests
{
    private const string V4Snippet = "deploy-vm/ufw/before.rules.awid";
    private const string V6Snippet = "deploy-vm/ufw/before6.rules.awid";

    private static string RepoFile(string relative, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative));

    private static string Read(string relative) => File.ReadAllText(RepoFile(relative)).Replace("\r\n", "\n");

    /// <summary>The lines between the AWID markers: exactly what is inserted into before.rules / before6.rules.</summary>
    private static List<string> Block(string snippet)
    {
        var text = Read(snippet);
        var start = text.IndexOf("# >>> AWID host-input >>>", StringComparison.Ordinal);
        var end = text.IndexOf("# <<< AWID host-input <<<", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "markers missing");
        return text[start..end].Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("-A ", StringComparison.Ordinal)).ToList();
    }

    // ---- static ----------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(V4Snippet, "ufw-before-input")]
    [InlineData(V6Snippet, "ufw6-before-input")]
    public void The_snippet_is_exactly_a_reply_only_accept_followed_by_a_drop_for_tenant_bridges(string snippet, string chain)
    {
        Assert.Equal(
        [
            $"-A {chain} -i deploy+ -m conntrack --ctstate RELATED,ESTABLISHED --ctdir REPLY -j ACCEPT",
            $"-A {chain} -i deploy+ -j DROP",
        ], Block(snippet));
    }

    [Theory]
    [InlineData(V4Snippet)]
    [InlineData(V6Snippet)]
    public void The_snippet_touches_only_tenant_bridges_and_no_other_chain_or_policy(string snippet)
    {
        var text = Read(snippet);
        var rules = Block(snippet);

        Assert.All(rules, r => Assert.Contains("-i deploy+", r));                 // nothing but tenant-bridge traffic
        Assert.All(rules, r => Assert.StartsWith(snippet == V4Snippet ? "-A ufw-before-input " : "-A ufw6-before-input ", r));
        Assert.DoesNotContain("-P ", text);                                       // no policy change
        Assert.DoesNotContain("-F ", text);                                       // no flush
        Assert.DoesNotContain("COMMIT", text);                                    // it is inserted into ufw's own *filter section
        Assert.DoesNotContain("FORWARD", string.Join('\n', rules));
        Assert.DoesNotContain("DOCKER", string.Join('\n', rules));
    }

    [Theory]
    [InlineData(V4Snippet)]
    [InlineData(V6Snippet)]
    public void The_only_accept_is_the_reply_direction_of_a_connection_the_host_started(string snippet)
    {
        var accepts = Block(snippet).Where(r => r.EndsWith("-j ACCEPT", StringComparison.Ordinal)).ToList();
        var accept = Assert.Single(accepts);

        Assert.Contains("--ctdir REPLY", accept);                                  // never "any established flow": a tenant-started flow is not accepted
        Assert.Contains("--ctstate RELATED,ESTABLISHED", accept);
        Assert.DoesNotContain("NEW", accept);
        // The accept comes first, the drop second: reversed, the Runtime Manager's health-check replies would be dropped.
        Assert.True(Block(snippet).IndexOf(accept) < Block(snippet).FindIndex(r => r.EndsWith("-j DROP", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(V4Snippet)]
    [InlineData(V6Snippet)]
    public void The_snippet_says_where_it_goes_and_that_nothing_installs_it(string snippet)
    {
        var text = Read(snippet);
        Assert.Contains("# End required lines", text);
        Assert.Contains("# allow all on loopback", text);
        Assert.Contains("NOT INSTALLED BY ANYTHING IN THIS REPOSITORY", text);
    }

    [Fact]
    public void The_m1_host_input_design_is_documented_with_install_and_rollback_and_without_a_service_restart()
    {
        var runbook = Read("docs/deploy-vm-setup.md");
        var section = runbook[runbook.IndexOf("Host-input protection (M1)", StringComparison.Ordinal)..].Split("\n## ")[0];

        Assert.Contains("before.rules.awid", section);
        Assert.Contains("before6.rules.awid", section);
        Assert.Contains("ufw reload", section);
        Assert.Contains("rollback", section, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--test", section);                                        // validated before it is applied
        Assert.DoesNotContain("systemctl restart docker", section);
        Assert.DoesNotContain("sudo reboot", section, StringComparison.OrdinalIgnoreCase);      // no step reboots the VM
        Assert.DoesNotContain("shutdown -r", section, StringComparison.OrdinalIgnoreCase);
    }

    // ---- the INPUT model --------------------------------------------------------------------------------------------------

    private enum Verdict { Accept, Drop, Return }

    private sealed record Packet(string In, string Proto, int? DPort = null, string[]? States = null, string Dir = "ORIGINAL", int? IcmpType = null, int HopLimit = 64)
    {
        public string[] CtStates => States ?? ["NEW"];
    }

    private static bool InterfaceMatches(string pattern, string name) =>
        pattern.EndsWith('+') ? name.StartsWith(pattern[..^1], StringComparison.Ordinal) : name == pattern;

    private static Verdict Evaluate(IEnumerable<string> rules, Packet p)
    {
        foreach (var rule in rules)
        {
            var t = rule.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var matches = true;
            Verdict? target = null;
            for (var i = 0; i < t.Length; i++)
            {
                switch (t[i])
                {
                    case "-A": i++; break;
                    case "-m": i++; break;                                        // module name
                    case "-i": matches &= InterfaceMatches(t[++i], p.In); break;
                    case "-p": { var proto = t[++i]; matches &= proto == p.Proto; break; }
                    case "--dport": matches &= p.DPort == int.Parse(t[++i]); break;
                    case "--ctstate": matches &= t[++i].Split(',').Any(s => p.CtStates.Contains(s)); break;
                    case "--ctdir": matches &= p.Dir == t[++i]; break;
                    case "--icmp-type": case "--icmpv6-type": matches &= p.IcmpType == int.Parse(t[++i]); break;
                    case "--hl-eq": matches &= p.HopLimit == int.Parse(t[++i]); break;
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
        return Verdict.Return;   // end of the chain: INPUT's policy applies
    }

    /// <summary>INPUT's policy on the Deploy VM is DROP (measured), so a packet nothing accepts is dropped.</summary>
    private static Verdict Final(Verdict v) => v == Verdict.Return ? Verdict.Drop : v;

    // ufw's input chain on the Deploy VM, flattened from the measured iptables-save output (ufw-before-input, then ufw-user-input
    // for the rules "ufw allow 22/80/443" create). Only the rules that matter for these packets are modelled.
    private static readonly string[] V4UfwTail =
    [
        "-A ufw-before-input -i lo -j ACCEPT",
        "-A ufw-before-input -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT",
        "-A ufw-before-input -m conntrack --ctstate INVALID -j DROP",
        "-A ufw-before-input -p icmp -m icmp --icmp-type 8 -j ACCEPT",
        "-A ufw-before-input -p tcp -m tcp --dport 22 -j ACCEPT",
        "-A ufw-before-input -p tcp -m tcp --dport 80 -j ACCEPT",
        "-A ufw-before-input -p tcp -m tcp --dport 443 -j ACCEPT",
    ];

    private static readonly string[] V6UfwTail =
    [
        "-A ufw6-before-input -i lo -j ACCEPT",
        "-A ufw6-before-input -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT",
        "-A ufw6-before-input -m conntrack --ctstate INVALID -j DROP",
        "-A ufw6-before-input -p ipv6-icmp -m icmp6 --icmpv6-type 128 -j ACCEPT",
        "-A ufw6-before-input -p ipv6-icmp -m icmp6 --icmpv6-type 135 -m hl --hl-eq 255 -j ACCEPT",
        "-A ufw6-before-input -p ipv6-icmp -m icmp6 --icmpv6-type 136 -m hl --hl-eq 255 -j ACCEPT",
        "-A ufw6-before-input -p tcp -m tcp --dport 22 -j ACCEPT",
        "-A ufw6-before-input -p tcp -m tcp --dport 80 -j ACCEPT",
        "-A ufw6-before-input -p tcp -m tcp --dport 443 -j ACCEPT",
    ];

    private static List<string> With(string snippet, string[] tail) => [.. Block(snippet), .. tail];
    private static List<string> Without(string[] tail) => [.. tail];

    private static List<string> V4With => With(V4Snippet, V4UfwTail);
    private static List<string> V6With => With(V6Snippet, V6UfwTail);

    private const string TenantA = "deploy-aaaa1111";
    private const string TenantB = "deploy-bbbb2222";
    private const string Infra = "awid-infra";
    private const string Nic = "eth0";

    private static void Expect(Verdict expected, List<string> chain, Packet p) => Assert.Equal(expected, Final(Evaluate(chain, p)));

    // ---- matrix: IPv4 -------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(TenantA)]
    [InlineData(TenantB)]
    [InlineData("deploy-00000000")]
    [InlineData("deploy-ffffffff")]
    public void V4_a_tenant_cannot_open_a_connection_to_the_host_on_any_port_it_could_reach_before(string tenant)
    {
        foreach (var port in new[] { 22, 80, 443 })
        {
            var packet = new Packet(tenant, "tcp", port);
            Expect(Verdict.Accept, Without(V4UfwTail), packet);   // CONTROL: without the snippet a tenant reaches the host's sshd, 80 and 443
            Expect(Verdict.Drop, V4With, packet);
        }
    }

    [Theory]
    [InlineData(25)] [InlineData(53)] [InlineData(2019)] [InlineData(2375)] [InlineData(2376)] [InlineData(5432)] [InlineData(5000)] [InlineData(9090)] [InlineData(8080)] [InlineData(65535)]
    public void V4_a_tenant_cannot_reach_other_host_ports_either(int port)
    {
        Expect(Verdict.Drop, V4With, new Packet(TenantA, "tcp", port));
        Expect(Verdict.Drop, V4With, new Packet(TenantA, "udp", port));
    }

    [Fact]
    public void V4_a_tenant_cannot_ping_or_use_udp_against_the_host()
    {
        var echo = new Packet(TenantA, "icmp", IcmpType: 8);
        Expect(Verdict.Accept, Without(V4UfwTail), echo);       // CONTROL
        Expect(Verdict.Drop, V4With, echo);
        Expect(Verdict.Drop, V4With, new Packet(TenantA, "udp", 67));    // DHCP
        Expect(Verdict.Drop, V4With, new Packet(TenantA, "udp", 5353));  // mDNS
    }

    [Fact]
    public void V4_replies_to_connections_the_host_started_are_accepted_so_health_checks_work()
    {
        // The Runtime Manager's health check: host -> tenant. The tenant's replies arrive on the tenant bridge, in the REPLY direction.
        Expect(Verdict.Accept, V4With, new Packet(TenantA, "tcp", States: ["ESTABLISHED"], Dir: "REPLY"));
        Expect(Verdict.Accept, V4With, new Packet(TenantA, "tcp", States: ["RELATED"], Dir: "REPLY"));        // e.g. an ICMP error about it
        Expect(Verdict.Accept, V4With, new Packet(TenantB, "tcp", States: ["ESTABLISHED"], Dir: "REPLY"));
    }

    [Fact]
    public void V4_a_flow_a_tenant_started_before_the_rule_existed_is_cut_even_though_conntrack_holds_it_as_established()
    {
        var stale = new Packet(TenantA, "tcp", 22, ["ESTABLISHED"], "ORIGINAL");
        Expect(Verdict.Accept, Without(V4UfwTail), stale);      // CONTROL: ufw's own conntrack accept would let it live on for days
        Expect(Verdict.Drop, V4With, stale);
        Expect(Verdict.Drop, V4With, new Packet(TenantA, "tcp", 22, ["RELATED"], "ORIGINAL"));
    }

    [Fact]
    public void V4_invalid_packets_from_a_tenant_are_dropped() =>
        Expect(Verdict.Drop, V4With, new Packet(TenantA, "tcp", 22, ["INVALID"]));

    [Fact]
    public void V4_traffic_from_the_internet_nic_is_exactly_what_it_was()
    {
        foreach (var packet in new[]
        {
            new Packet(Nic, "tcp", 22), new Packet(Nic, "tcp", 80), new Packet(Nic, "tcp", 443), new Packet(Nic, "tcp", 5432),
            new Packet(Nic, "icmp", IcmpType: 8), new Packet(Nic, "udp", 53), new Packet(Nic, "tcp", 22, ["ESTABLISHED"]),
        })
            Assert.Equal(Final(Evaluate(Without(V4UfwTail), packet)), Final(Evaluate(V4With, packet)));

        Expect(Verdict.Accept, V4With, new Packet(Nic, "tcp", 22));     // SSH from outside still works
        Expect(Verdict.Accept, V4With, new Packet(Nic, "tcp", 443));
        Expect(Verdict.Drop, V4With, new Packet(Nic, "tcp", 5432));
    }

    [Fact]
    public void V4_loopback_traffic_is_untouched() => Expect(Verdict.Accept, V4With, new Packet("lo", "tcp", 5432));

    [Fact]
    public void V4_the_infrastructure_bridge_is_not_covered_by_this_change()
    {
        // Documented gap: containers on awid-infra (Caddy, PostgreSQL, the Deploy API) are trusted infrastructure and are not
        // subject to the host-input rules. Unchanged from before; recorded here so it cannot be mistaken for protection.
        foreach (var port in new[] { 22, 80, 443 })
        {
            var packet = new Packet(Infra, "tcp", port);
            Assert.Equal(Verdict.Accept, Final(Evaluate(V4With, packet)));
            Assert.Equal(Verdict.Accept, Final(Evaluate(Without(V4UfwTail), packet)));
        }
    }

    [Fact]
    public void V4_a_bridge_that_does_not_follow_the_deploy_naming_contract_is_not_covered()
    {
        // Why NetworkManager must create the bridge as deploy-<8 hex>: Docker's default name br-<id> would bypass these rules.
        var packet = new Packet("br-0123456789ab", "tcp", 22);
        Expect(Verdict.Accept, V4With, packet);
    }

    // ---- matrix: IPv6 ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(TenantA)]
    [InlineData(TenantB)]
    public void V6_a_tenant_cannot_open_a_connection_to_the_host(string tenant)
    {
        foreach (var port in new[] { 22, 80, 443, 5432, 2375 })
        {
            var packet = new Packet(tenant, "tcp", port);
            if (port is 22 or 80 or 443) Expect(Verdict.Accept, Without(V6UfwTail), packet);   // CONTROL
            Expect(Verdict.Drop, V6With, packet);
        }
    }

    [Fact]
    public void V6_neighbour_discovery_and_ping_from_a_tenant_bridge_to_the_host_are_dropped()
    {
        // A consequence, intended while tenants have no IPv6: nothing on a tenant bridge needs to talk IPv6 to the host.
        // Enabling IPv6 on a tenant network needs an explicit, reviewed ICMPv6 exception (see deploy-vm/ufw/before6.rules.awid).
        var ns = new Packet(TenantA, "ipv6-icmp", IcmpType: 135, HopLimit: 255);
        var echo = new Packet(TenantA, "ipv6-icmp", IcmpType: 128);
        Expect(Verdict.Accept, Without(V6UfwTail), ns);         // CONTROL
        Expect(Verdict.Accept, Without(V6UfwTail), echo);
        Expect(Verdict.Drop, V6With, ns);
        Expect(Verdict.Drop, V6With, echo);
    }

    [Fact]
    public void V6_replies_to_host_started_connections_are_accepted_and_tenant_started_established_flows_are_cut()
    {
        Expect(Verdict.Accept, V6With, new Packet(TenantA, "tcp", States: ["ESTABLISHED"], Dir: "REPLY"));
        Expect(Verdict.Drop, V6With, new Packet(TenantA, "tcp", 22, ["ESTABLISHED"], "ORIGINAL"));
    }

    [Fact]
    public void V6_traffic_from_the_internet_nic_and_loopback_is_exactly_what_it_was()
    {
        foreach (var packet in new[]
        {
            new Packet(Nic, "tcp", 22), new Packet(Nic, "tcp", 5432), new Packet(Nic, "ipv6-icmp", IcmpType: 135, HopLimit: 255),
            new Packet(Nic, "ipv6-icmp", IcmpType: 128), new Packet("lo", "tcp", 5432),
        })
            Assert.Equal(Final(Evaluate(Without(V6UfwTail), packet)), Final(Evaluate(V6With, packet)));
        Expect(Verdict.Accept, V6With, new Packet(Nic, "ipv6-icmp", IcmpType: 135, HopLimit: 255));   // the host's own neighbour discovery is intact
    }

    // ---- negative controls: the matrix must fail when the rules are weakened -------------------------------------------------------

    [Fact]
    public void Control_without_the_drop_a_tenant_reaches_the_host_again()
    {
        var chain = V4With.Where(r => !r.EndsWith("-j DROP", StringComparison.Ordinal) || !r.Contains("-i deploy+")).ToList();
        Assert.Equal(Verdict.Accept, Final(Evaluate(chain, new Packet(TenantA, "tcp", 22))));
    }

    [Fact]
    public void Control_with_the_reply_rule_matching_any_direction_a_stale_tenant_flow_survives()
    {
        var weakened = V4With.Select(r => r.Replace(" --ctdir REPLY", "")).ToList();
        Assert.Equal(Verdict.Accept, Final(Evaluate(weakened, new Packet(TenantA, "tcp", 22, ["ESTABLISHED"], "ORIGINAL"))));   // exactly what --ctdir REPLY prevents
        Assert.Equal(Verdict.Drop, Final(Evaluate(V4With, new Packet(TenantA, "tcp", 22, ["ESTABLISHED"], "ORIGINAL"))));
    }

    [Fact]
    public void Control_with_the_drop_before_the_reply_accept_health_check_replies_would_be_lost()
    {
        List<string> reversed = [V4With[1], V4With[0], .. V4With.Skip(2)];
        Assert.Equal(Verdict.Drop, Final(Evaluate(reversed, new Packet(TenantA, "tcp", States: ["ESTABLISHED"], Dir: "REPLY"))));
        Assert.Equal(Verdict.Accept, Final(Evaluate(V4With, new Packet(TenantA, "tcp", States: ["ESTABLISHED"], Dir: "REPLY"))));
    }

    [Fact]
    public void Control_with_the_snippet_placed_behind_ufws_own_rules_the_tenant_reaches_sshd_again()
    {
        var behind = new List<string>([.. V4UfwTail, .. Block(V4Snippet)]);
        Assert.Equal(Verdict.Accept, Final(Evaluate(behind, new Packet(TenantA, "tcp", 22))));   // why "first" matters, and why the verifier checks it
    }

    [Fact]
    public void The_interpreter_rejects_syntax_it_does_not_model()
    {
        Assert.Throws<NotSupportedException>(() => Evaluate(["-A c -i deploy+ --frobnicate 1 -j DROP"], new Packet(TenantA, "tcp", 22)));
        Assert.Throws<NotSupportedException>(() => Evaluate(["-A c -i deploy+ -j LOG"], new Packet(TenantA, "tcp", 22)));
    }
}

/// <summary>
/// deploy-vm/tests/host-input-netns-test.sh creates network namespaces and loads iptables rules. These checks pin that it can only
/// ever do that inside throw-away "awidtest-*" namespaces of a disposable container: it must not touch the namespace it runs in,
/// the real VMs, packages, modules or services.
/// </summary>
public sealed class HostInputNetnsScriptTests
{
    private const string Path_ = "deploy-vm/tests/host-input-netns-test.sh";

    private static string Raw([CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", Path_))).Replace("\r\n", "\n");

    [Fact]
    public void It_refuses_the_real_vms_non_containers_and_non_root_before_creating_anything()
    {
        var raw = Raw();
        var guards = raw.IndexOf("# ---- guards", StringComparison.Ordinal);
        var firstNamespace = raw.IndexOf("ip netns add", StringComparison.Ordinal);

        Assert.True(guards > 0 && guards < firstNamespace);
        Assert.Contains("awid-deploy-vm | awid-tunnel*) refuse", raw);
        Assert.Contains("[ -e /.dockerenv ]", raw);
        Assert.Contains("id -u", raw);
        Assert.Contains("awidtest-* namespaces already exist", raw);
    }

    [Fact]
    public void Every_firewall_command_runs_inside_the_throw_away_host_namespace()
    {
        var lines = Raw().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
        // Commands only: text inside quotes (messages, the tool list) is not a command.
        static string WithoutQuotedText(string l) => Regex.Replace(Regex.Replace(l, "\"[^\"]*\"", "\"\""), "'[^']*'", "''");
        var firewall = lines.Where(l => Regex.IsMatch(WithoutQuotedText(l), @"(?<![-\w/])ip6?tables(-restore|-save)?\b") && !Regex.IsMatch(l, @"^(for tool in|command -v)")).ToList();

        Assert.NotEmpty(firewall);
        foreach (var line in firewall)
            Assert.True(Regex.IsMatch(line, @"\bhx\b"), $"firewall command outside the hx wrapper: {line}");
        Assert.Contains("hx() { ip netns exec awidtest-host \"$@\"; }", Raw());
    }

    [Fact]
    public void It_only_creates_and_removes_awidtest_namespaces_and_installs_nothing()
    {
        var raw = Raw();
        foreach (Match m in Regex.Matches(raw, @"^[^#\n]*\bip netns (add|del|exec)\s+""?(\S+)", RegexOptions.Multiline))
            Assert.StartsWith("awidtest-", m.Groups[2].Value.Trim('"').Replace("\"", ""));

        var code = PreflightScriptTests.ExecutableText(raw);
        foreach (var pattern in new[] { @"\b(?:apt|apt-get|dpkg|snap|pip3?|npm|yum|dnf|rpm)\b", @"\b(?:modprobe|rmmod|insmod)\b", @"\bsysctl\b", @"\bsystemctl\b", @"\bdocker\b", @"\b(?:ssh|scp|curl|wget)\s", @"\b(?:reboot|shutdown|poweroff)\b", @"\beval\b" })
            Assert.False(Regex.IsMatch(code, pattern), $"forbidden: {pattern}");
    }

    [Fact]
    public void It_has_valid_bash_syntax_and_ends_with_a_result_line_and_a_meaningful_exit_code()
    {
        var raw = Raw();
        Assert.Contains("=== RESULT:", raw);
        Assert.Contains("[ \"${FAIL}\" -eq 0 ]", raw);
        Assert.Contains("trap cleanup EXIT", raw);

        if (BashFactAttribute.BashPath is null) return;
        var psi = new System.Diagnostics.ProcessStartInfo(BashFactAttribute.BashPath, "-n") { RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false };
        using var process = System.Diagnostics.Process.Start(psi)!;
        process.StandardInput.Write(raw);
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }
}

/// <summary>Runs only in a privileged throw-away Linux container: set AWID_TEST_NETNS=1 (the isolated test container does, after installing iptables, iproute2, socat and ping).</summary>
public sealed class NetnsFactAttribute : FactAttribute
{
    public static bool Enabled => Environment.GetEnvironmentVariable("AWID_TEST_NETNS") == "1";

    public NetnsFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || BashFactAttribute.BashPath is null || !Enabled)
            Skip = "set AWID_TEST_NETNS=1 inside a privileged disposable Linux container (docker run --privileged) with iptables, iproute2, socat and iputils-ping installed.";
    }
}

/// <summary>
/// INTEGRATION with a real kernel: runs deploy-vm/tests/host-input-netns-test.sh, which builds throw-away network namespaces and sends real
/// TCP, ICMP and IPv6 traffic through a real iptables with the composed ufw rules, installs the rules twice, checks the exact rule counts, and
/// runs the firewall verifier against the real iptables-save output. The script refuses to run outside a container and on the real VMs.
/// </summary>
public sealed class HostInputNetnsIntegrationTests
{
    [NetnsFact]
    public void Real_traffic_through_a_real_iptables_passes_every_check()
    {
        var repo = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(CallerPath()))!, "..", ".."));
        var psi = new System.Diagnostics.ProcessStartInfo(BashFactAttribute.BashPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(Path.Combine(repo, "deploy-vm", "tests", "host-input-netns-test.sh"));
        psi.ArgumentList.Add("--repo");
        psi.ArgumentList.Add(repo);
        using var process = System.Diagnostics.Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(15 * 60 * 1000), "the netns test did not finish in 15 minutes");

        Assert.True(process.ExitCode == 0, output);
        Assert.Matches(@"=== RESULT: \d+ passed, 0 failed, 0 skipped ===", output);
        var passed = int.Parse(Regex.Match(output, @"RESULT: (\d+) passed").Groups[1].Value);
        Assert.True(passed >= 42, $"expected the full matrix (42 checks at Stage 1.1), got {passed}");
        Assert.Contains("exactly 2 host-input rules per family", output);        // the install-twice check ran
    }

    private static string CallerPath([CallerFilePath] string path = "") => path;
}
