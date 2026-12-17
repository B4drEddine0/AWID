using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Awid.Runtime;

namespace Awid.Tests.Deploy;

/// <summary>
/// STATIC checks of the Deploy VM repository artefacts (deploy-vm/*, docs/deploy-vm-setup.md, the Deploy section of
/// docs/deploy-architecture.md). They read the files and reason about them; they do NOT execute iptables, Docker,
/// Caddy or systemd, so a pass here is NOT Linux-host verification — the host checks are in
/// docs/deploy-vm-setup.md (sections 7, 8 and the post-provisioning checklist).
///
/// WHAT THE SYSTEMD / RULE-LOADING TESTS PROVE: the declared relationships (Before/After/Requires/PartOf/WantedBy and the
/// docker.service drop-in) form an acyclic order preload → docker → firewall → runtime; every restore invocation uses
/// --noflush; each rule file is a single restore transaction that names only the DOCKER-USER chain and flushes only that
/// chain; both units load identical files. WHAT THEY DO NOT PROVE (needs a Linux host with systemd, Docker and iptables):
/// that systemd actually runs the jobs in that order and re-runs the unit on each Docker start path, that dockerd has
/// created its chains by the time it reports READY, that Docker leaves an existing DOCKER-USER chain alone, that
/// "iptables-restore --noflush" leaves unrelated chains and counters intact on the installed backend, and that no packet
/// is unfiltered during a reload. See docs/deploy-vm-setup.md section 7, checks (g)-(j).
/// </summary>
public sealed class DeployVmConfigTests
{
    private const string V4 = "deploy-vm/firewall/docker-user.v4.rules";
    private const string V6 = "deploy-vm/firewall/docker-user.v6.rules";
    private const string Compose = "deploy-vm/docker-compose.yml";
    private const string CaddyfilePath = "deploy-vm/Caddyfile";
    private const string Runbook = "docs/deploy-vm-setup.md";
    private const string Architecture = "docs/deploy-architecture.md";
    private const string Script = "deploy-vm/iptables-setup.sh";

    // ---- helpers ----------------------------------------------------------------------------------------------

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));

    private static string Read(string relativePath) => File.ReadAllText(RepoFile(relativePath)).Replace("\r\n", "\n");

    /// <summary>Trimmed, non-empty, non-comment lines.</summary>
    private static string[] Lines(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToArray();

    private static List<string> Rules(string relativePath) =>
        Lines(Read(relativePath)).Where(l => l.StartsWith("-A ", StringComparison.Ordinal)).ToList();

    private static int Find(List<string> rules, string exactRule)
    {
        var i = rules.IndexOf(exactRule);
        Assert.True(i >= 0, $"Rule not found: {exactRule}");
        return i;
    }

    /// <summary>ACCEPT rules that an earlier unconditional DROP for the same destination makes unreachable.</summary>
    private static List<string> FindShadowedAccepts(IReadOnlyList<string> rules)
    {
        var shadowed = new List<string>();
        for (var i = 0; i < rules.Count; i++)
        {
            if (!rules[i].EndsWith("-j ACCEPT", StringComparison.Ordinal)) continue;
            var destination = Regex.Match(rules[i], @"-d (\S+)");
            if (!destination.Success) continue;
            var catchAllDrop = $"-A DOCKER-USER -d {destination.Groups[1].Value} -j DROP";
            for (var j = 0; j < i; j++)
            {
                if (rules[j] == catchAllDrop) { shadowed.Add(rules[i]); break; }
            }
        }
        return shadowed;
    }

    private readonly record struct Cidr(uint Start, uint End)
    {
        public static Cidr Parse(string text)
        {
            var parts = text.Split('/');
            var b = IPAddress.Parse(parts[0]).GetAddressBytes();
            var address = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
            var length = int.Parse(parts[1]);
            var mask = length == 0 ? 0u : uint.MaxValue << (32 - length);
            var start = address & mask;
            return new Cidr(start, start | ~mask);
        }

        public bool Overlaps(Cidr other) => Start <= other.End && other.Start <= End;
        public bool Contains(Cidr other) => Start <= other.Start && other.End <= End;
    }

    private static string StripComments(string text) =>
        string.Join('\n', text.Split('\n').Where(l => !l.TrimStart().StartsWith('#')));

    private static string ServiceBlock(string compose, string service)
    {
        var lines = compose.Split('\n');
        var start = Array.FindIndex(lines, l => l == $"  {service}:");
        Assert.True(start >= 0, $"service '{service}' not found in {Compose}");
        var end = Array.FindIndex(lines, start + 1, l => l.Length > 0 && !l.StartsWith("   ", StringComparison.Ordinal));
        if (end < 0) end = lines.Length;
        return StripComments(string.Join('\n', lines[start..end]));
    }

    /// <summary>Key/value pairs of a systemd unit (all sections merged); repeated keys keep every value.</summary>
    private static Dictionary<string, List<string>> Unit(string relativePath)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var line in Lines(Read(relativePath)))
        {
            if (line.StartsWith('[')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            if (!map.TryGetValue(key, out var values)) map[key] = values = [];
            values.Add(line[(eq + 1)..].Trim());
        }
        return map;
    }

    private static string[] Words(Dictionary<string, List<string>> unit, string key) =>
        unit.TryGetValue(key, out var values) ? values.SelectMany(v => v.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray() : [];

    // ---- 1. Firewall rule files: structure -------------------------------------------------------------------------

    [Theory]
    [InlineData(V4)]
    [InlineData(V6)]
    public void Rule_files_replace_only_the_DOCKER_USER_chain_in_one_restore_transaction(string file)
    {
        var lines = Lines(Read(file));

        // One table, one transaction: a single *filter ... COMMIT, so the flush and the appends are applied together.
        Assert.Equal("*filter", lines[0]);
        Assert.Single(lines, l => l.StartsWith('*'));
        Assert.Equal("COMMIT", lines[^1]);
        Assert.Single(lines, l => l == "COMMIT");
        // The chain is declared (created if absent, e.g. the pre-load before Docker) and then flushed explicitly, so the
        // result is exactly the rules below whether or not the chain existed or already held an earlier copy.
        Assert.Equal(":DOCKER-USER - [0:0]", lines[1]);
        Assert.Single(lines, l => l.StartsWith(':'));
        Assert.Equal("-F DOCKER-USER", lines[2]);
        Assert.Single(lines, l => l.StartsWith("-F", StringComparison.Ordinal));
        // Everything after the flush is an append to DOCKER-USER: no -I/-X/-P/-N/-D, no other table.
        foreach (var line in lines[3..^1])
        {
            Assert.StartsWith("-A DOCKER-USER ", line);
        }
        // DOCKER-USER is the only chain the file names anywhere, so no other chain can be flushed or changed.
        var chains = lines.Select(l => Regex.Match(l, @"^(?:-[AFXNIDP]\s+|:)(\S+)")).Where(m => m.Success).Select(m => m.Groups[1].Value).Distinct();
        Assert.Equal(["DOCKER-USER"], chains);
    }

    // ---- 2. IPv4 rules: order and required exceptions ---------------------------------------------------------------

    [Fact]
    public void V4_rules_are_exactly_the_approved_ordered_set()
    {
        string[] expected =
        [
            "-A DOCKER-USER -i deploy-+ -o deploy-+ -m physdev ! --physdev-is-bridged -j DROP",
            "-A DOCKER-USER -i deploy-+ -o awid-infra -j DROP",
            "-A DOCKER-USER -i awid-infra -o deploy-+ -j DROP",
            "-A DOCKER-USER -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT",
            "-A DOCKER-USER -i awid-infra -o awid-infra -j ACCEPT",
            "-A DOCKER-USER -o awid-infra -p tcp -m conntrack --ctstate DNAT -m multiport --dports 80,443 -j ACCEPT",
            "-A DOCKER-USER -d 169.254.169.254/32 -j DROP",
            "-A DOCKER-USER -d 169.254.0.0/16 -j DROP",
            "-A DOCKER-USER -d 10.0.0.0/8 -j DROP",
            "-A DOCKER-USER -d 172.16.0.0/12 ! -o deploy-+ -j DROP",
            "-A DOCKER-USER -d 192.168.0.0/16 -j DROP",
            "-A DOCKER-USER -d 127.0.0.0/8 -j DROP",
            "-A DOCKER-USER -d 168.63.129.16/32 -p udp --dport 53 -j ACCEPT",
            "-A DOCKER-USER -d 168.63.129.16/32 -p tcp --dport 53 -j ACCEPT",
            "-A DOCKER-USER -d 168.63.129.16/32 -j DROP",
            "-A DOCKER-USER -p tcp --dport 25 -j DROP",
            "-A DOCKER-USER -p tcp --dport 465 -j DROP",
            "-A DOCKER-USER -p tcp --dport 587 -j DROP",
            "-A DOCKER-USER -p tcp --dport 2019 -j DROP",
            "-A DOCKER-USER -p tcp --dport 2375 -j DROP",
            "-A DOCKER-USER -p tcp --dport 2376 -j DROP",
            "-A DOCKER-USER -j RETURN",
        ];

        Assert.Equal(expected, Rules(V4));
    }

    [Fact]
    public void V4_return_traffic_is_accepted_before_any_private_range_drop()
    {
        var rules = Rules(V4);
        var conntrack = Find(rules, "-A DOCKER-USER -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT");
        var firstDestinationDrop = rules.FindIndex(r => r.Contains(" -d ", StringComparison.Ordinal) && r.EndsWith("-j DROP", StringComparison.Ordinal));

        // Replies to infra containers are addressed to 172.x: the accept must precede every destination-based DROP.
        Assert.True(conntrack < firstDestinationDrop);
        // The ONLY rules ahead of it are the three interface-pair isolation DROPs (see the next test).
        Assert.Equal(3, conntrack);
    }

    [Fact]
    public void Isolation_drops_precede_the_conntrack_accept_so_an_established_flow_across_a_tenant_boundary_cannot_survive_on_it()
    {
        string[] isolation =
        [
            "-A DOCKER-USER -i deploy-+ -o deploy-+ -m physdev ! --physdev-is-bridged -j DROP",
            "-A DOCKER-USER -i deploy-+ -o awid-infra -j DROP",
            "-A DOCKER-USER -i awid-infra -o deploy-+ -j DROP",
        ];
        const string conntrack = "-A DOCKER-USER -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT";

        foreach (var rules in new[] { Rules(V4), Rules(V6) })
        {
            // Exactly these three come first, in this order, then the conntrack accept.
            Assert.Equal(isolation, rules.Take(3));
            Assert.Equal(3, Find(rules, conntrack));
            // Nothing ahead of the conntrack accept admits traffic or matches on anything but an interface pair.
            Assert.All(rules.Take(3), r => Assert.EndsWith("-j DROP", r, StringComparison.Ordinal));
            Assert.All(rules.Take(3), r => Assert.DoesNotContain(" -d ", r, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void V4_wire_server_dns_exceptions_are_evaluated_before_the_wire_server_drop()
    {
        var rules = Rules(V4);
        var udp = Find(rules, "-A DOCKER-USER -d 168.63.129.16/32 -p udp --dport 53 -j ACCEPT");
        var tcp = Find(rules, "-A DOCKER-USER -d 168.63.129.16/32 -p tcp --dport 53 -j ACCEPT");
        var drop = Find(rules, "-A DOCKER-USER -d 168.63.129.16/32 -j DROP");

        Assert.True(udp < drop && tcp < drop, "the port-53 ACCEPTs must come before the catch-all Wire Server DROP");
    }

    [Fact]
    public void V4_no_accept_rule_is_shadowed_by_an_earlier_catch_all_drop()
    {
        Assert.Empty(FindShadowedAccepts(Rules(V4)));
    }

    [Fact]
    public void The_shadow_check_detects_the_original_insert_order_bug()
    {
        // The first iptables-setup.sh used "iptables -I" for the Wire Server rules, which reverses them: the DROP ended
        // up above the DNS ACCEPTs and container DNS to 168.63.129.16 was dropped. This is that effective order.
        string[] originalEffectiveOrder =
        [
            "-A DOCKER-USER -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT",
            "-A DOCKER-USER -d 168.63.129.16/32 -j DROP",
            "-A DOCKER-USER -d 168.63.129.16/32 -p udp --dport 53 -j ACCEPT",
            "-A DOCKER-USER -d 168.63.129.16/32 -p tcp --dport 53 -j ACCEPT",
        ];

        Assert.Equal(2, FindShadowedAccepts(originalEffectiveOrder).Count);
    }

    [Fact]
    public void V4_the_complete_set_of_accept_exceptions_is_pinned()
    {
        // Adding an exception weakens the firewall. This list must be changed deliberately, with a review.
        string[] accepts =
        [
            "-A DOCKER-USER -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT",
            "-A DOCKER-USER -i awid-infra -o awid-infra -j ACCEPT",
            "-A DOCKER-USER -o awid-infra -p tcp -m conntrack --ctstate DNAT -m multiport --dports 80,443 -j ACCEPT",
            "-A DOCKER-USER -d 168.63.129.16/32 -p udp --dport 53 -j ACCEPT",
            "-A DOCKER-USER -d 168.63.129.16/32 -p tcp --dport 53 -j ACCEPT",
        ];

        Assert.Equal(accepts, Rules(V4).Where(r => r.EndsWith("-j ACCEPT", StringComparison.Ordinal)));
    }

    [Fact]
    public void V4_tenant_to_infrastructure_isolation_is_explicit_and_precedes_every_exception_that_could_admit_it()
    {
        var rules = Rules(V4);
        var tenantToInfra = Find(rules, "-A DOCKER-USER -i deploy-+ -o awid-infra -j DROP");
        var infraToTenant = Find(rules, "-A DOCKER-USER -i awid-infra -o deploy-+ -j DROP");
        var ingress = Find(rules, "-A DOCKER-USER -o awid-infra -p tcp -m conntrack --ctstate DNAT -m multiport --dports 80,443 -j ACCEPT");
        var privateRange = Find(rules, "-A DOCKER-USER -d 172.16.0.0/12 ! -o deploy-+ -j DROP");

        // The public-ingress exception to awid-infra must not be reachable from a tenant bridge.
        Assert.True(tenantToInfra < ingress && infraToTenant < ingress);
        Assert.True(ingress < privateRange);
        // No rule ever accepts traffic that ENTERS from a tenant bridge.
        Assert.DoesNotContain(rules, r => r.Contains("-i deploy-+", StringComparison.Ordinal) && r.EndsWith("-j ACCEPT", StringComparison.Ordinal));
    }

    [Fact]
    public void V4_caddy_public_ingress_exception_is_limited_to_dnat_tcp_80_and_443_into_infra_net()
    {
        var rules = Rules(V4);
        var ingress = Assert.Single(rules, r => r.Contains("--ctstate DNAT", StringComparison.Ordinal));

        Assert.Equal("-A DOCKER-USER -o awid-infra -p tcp -m conntrack --ctstate DNAT -m multiport --dports 80,443 -j ACCEPT", ingress);
    }

    [Theory]
    [InlineData("169.254.169.254/32")]
    [InlineData("169.254.0.0/16")]
    [InlineData("10.0.0.0/8")]
    [InlineData("192.168.0.0/16")]
    [InlineData("127.0.0.0/8")]
    public void V4_blocks_each_infrastructure_destination(string cidr)
    {
        Find(Rules(V4), $"-A DOCKER-USER -d {cidr} -j DROP");
    }

    [Fact]
    public void V4_docker_private_range_drop_keeps_only_the_deploy_bridge_exception()
    {
        var rules = Rules(V4);

        Find(rules, "-A DOCKER-USER -d 172.16.0.0/12 ! -o deploy-+ -j DROP");
        // The exception is not applied to any other private range.
        Assert.DoesNotContain(rules, r => r.Contains("! -o", StringComparison.Ordinal) && !r.Contains("-d 172.16.0.0/12", StringComparison.Ordinal));
        var imds = Find(rules, "-A DOCKER-USER -d 169.254.169.254/32 -j DROP");
        var linkLocal = Find(rules, "-A DOCKER-USER -d 169.254.0.0/16 -j DROP");
        Assert.True(imds < linkLocal);
    }

    [Theory]
    [InlineData(25)]
    [InlineData(465)]
    [InlineData(587)]
    [InlineData(2019)]
    [InlineData(2375)]
    [InlineData(2376)]
    public void V4_blocks_outbound_mail_and_management_ports_individually(int port)
    {
        // A rule for port 25 does not cover 465 or 587, so every port needs its own rule.
        Find(Rules(V4), $"-A DOCKER-USER -p tcp --dport {port} -j DROP");
    }

    [Fact]
    public void V4_ends_with_a_single_unconditional_return()
    {
        var rules = Rules(V4);

        Assert.Equal("-A DOCKER-USER -j RETURN", rules[^1]);
        Assert.Single(rules, r => r.EndsWith("-j RETURN", StringComparison.Ordinal));
    }

    // ---- 3. IPv6 rules -------------------------------------------------------------------------------------------------

    [Fact]
    public void V6_rules_are_exactly_the_approved_ordered_set()
    {
        string[] expected =
        [
            "-A DOCKER-USER -i deploy-+ -o deploy-+ -m physdev ! --physdev-is-bridged -j DROP",
            "-A DOCKER-USER -i deploy-+ -o awid-infra -j DROP",
            "-A DOCKER-USER -i awid-infra -o deploy-+ -j DROP",
            "-A DOCKER-USER -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT",
            "-A DOCKER-USER -d fe80::/10 -j DROP",
            "-A DOCKER-USER -d fc00::/7 -j DROP",
            "-A DOCKER-USER -p tcp --dport 25 -j DROP",
            "-A DOCKER-USER -p tcp --dport 465 -j DROP",
            "-A DOCKER-USER -p tcp --dport 587 -j DROP",
            "-A DOCKER-USER -j RETURN",
        ];

        Assert.Equal(expected, Rules(V6));
    }

    // ---- 4. The Runtime Manager's firewall verification (rewritten in M1 Stage 1; resolves M2 conflicts 1 and 2) ------------

    /// <summary>
    /// M2 conflict 1 (the old verifier looked for "ESTABLISHED,RELATED" while iptables-save prints "RELATED,ESTABLISHED") and
    /// conflict 2 (it ran iptables-save, which needs CAP_NET_ADMIN) are gone: the Runtime Manager now only READS the status
    /// written by the root-owned deploy-vm/awid-firewall-verify.sh, which compares whole chains in order after normalising
    /// the way iptables-save prints them. See FirewallStatusTests and FirewallVerifyScriptTests.
    /// </summary>
    [Fact]
    public void The_runtime_firewall_verifier_no_longer_matches_substrings_of_iptables_output()
    {
        const BindingFlags all = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
        Assert.Null(typeof(FirewallVerifier).GetField("RequiredIpv4Rules", all));
        Assert.Null(typeof(FirewallVerifier).GetField("RequiredIpv6Rules", all));
        Assert.Null(typeof(FirewallVerifier).GetMethod("DumpRulesAsync", all));
    }

    [Fact]
    public void The_verifier_script_normalises_conntrack_state_order_the_way_iptables_save_prints_it()
    {
        var script = Read("deploy-vm/awid-firewall-verify.sh");
        Assert.Contains("s/ESTABLISHED,RELATED/RELATED,ESTABLISHED/", script);
        Assert.Contains("s/ -m (tcp|udp)//g", script);
    }


    // ---- 5. Docker address plan ----------------------------------------------------------------------------------------

    private const string Docker0Default = "172.17.0.0/16";
    private const string DockerPrivateBlock = "172.16.0.0/12";

    private static JsonElement DaemonConfig() => JsonDocument.Parse(Read("deploy-vm/docker-daemon.json")).RootElement;

    private static List<(string Name, Cidr Range)> AddressPlan()
    {
        // docker0 is configured explicitly (bip), so the plan checks what the daemon will really use, not an assumed Docker default.
        var plan = new List<(string, Cidr)> { ("docker0 (daemon bip)", Cidr.Parse(DaemonConfig().GetProperty("bip").GetString()!)) };

        var subnets = Regex.Matches(StripComments(Read(Compose)), @"subnet:\s*(\d+\.\d+\.\d+\.\d+/\d+)");
        Assert.Single(subnets);
        plan.Add(("infra-net (compose)", Cidr.Parse(subnets[0].Groups[1].Value)));

        var pools = DaemonConfig().GetProperty("default-address-pools").EnumerateArray().ToList();
        Assert.NotEmpty(pools);
        foreach (var pool in pools)
        {
            plan.Add(($"daemon pool {pool.GetProperty("base").GetString()}", Cidr.Parse(pool.GetProperty("base").GetString()!)));
        }
        return plan;
    }

    [Fact]
    public void Docker_address_ranges_do_not_overlap()
    {
        var plan = AddressPlan();

        for (var i = 0; i < plan.Count; i++)
        for (var j = i + 1; j < plan.Count; j++)
        {
            Assert.False(plan[i].Range.Overlaps(plan[j].Range), $"'{plan[i].Name}' overlaps '{plan[j].Name}'");
        }
    }

    [Fact]
    public void The_overlap_check_detects_the_original_configuration()
    {
        // The first revision gave the daemon pool 172.31.0.0/16 and compose infra-net 172.31.0.0/24.
        Assert.True(Cidr.Parse("172.31.0.0/16").Overlaps(Cidr.Parse("172.31.0.0/24")));
        Assert.False(Cidr.Parse("172.31.0.0/16").Overlaps(Cidr.Parse("172.30.0.0/24")));
    }

    [Fact]
    public void Docker_address_ranges_stay_inside_the_private_block_the_firewall_covers()
    {
        var block = Cidr.Parse(DockerPrivateBlock);

        foreach (var (name, range) in AddressPlan())
        {
            Assert.True(block.Contains(range), $"'{name}' is outside {DockerPrivateBlock}");
        }
    }

    [Fact]
    public void Tenant_pool_gives_each_network_a_slash_24_or_smaller_and_room_for_at_least_fifty_networks()
    {
        foreach (var pool in DaemonConfig().GetProperty("default-address-pools").EnumerateArray())
        {
            var baseLength = int.Parse(pool.GetProperty("base").GetString()!.Split('/')[1]);
            var size = pool.GetProperty("size").GetInt32();

            Assert.InRange(size, baseLength, 28);
            Assert.True(1L << (size - baseLength) >= 50, "the pool must hold at least 50 per-deployment networks (architecture section 5)");
        }
    }

    [Fact]
    public void Docker_daemon_config_rotates_container_logs()
    {
        var config = DaemonConfig();

        Assert.Equal("json-file", config.GetProperty("log-driver").GetString());
        Assert.Equal("10m", config.GetProperty("log-opts").GetProperty("max-size").GetString());
        Assert.Equal("3", config.GetProperty("log-opts").GetProperty("max-file").GetString());
    }

    [Fact]
    public void Bridge_names_in_compose_and_firewall_agree_and_fit_the_kernel_limit()
    {
        var compose = StripComments(Read(Compose));
        var bridge = Regex.Match(compose, @"com\.docker\.network\.bridge\.name:\s*(\S+)").Groups[1].Value;

        Assert.Equal("awid-infra", bridge);
        Assert.Contains($"-i {bridge} -o {bridge}", Read(V4));
        Assert.True(bridge.Length <= 15, "kernel interface names are limited to 15 characters");
        Assert.True("deploy-".Length + 8 <= 15, "deploy-<8 hex> tenant bridge names must fit the 15 character limit");
    }

    [Fact]
    public void Runbook_and_architecture_describe_the_same_address_plan_and_the_runbook_does_not_duplicate_the_daemon_config()
    {
        var runbook = Read(Runbook);
        var architecture = Read(Architecture);

        foreach (var range in new[] { Docker0Default, "172.30.0.0/24", "172.31.0.0/16" })
        {
            Assert.Contains(range, runbook);
            Assert.Contains(range, architecture);
        }
        // deploy-vm/docker-daemon.json is the single source of truth; an embedded copy would drift.
        Assert.DoesNotContain("default-address-pools", runbook);
        Assert.Contains("deploy-vm/docker-daemon.json /etc/docker/daemon.json", runbook);
    }

    // ---- 6. Caddy admin socket -------------------------------------------------------------------------------------------

    private const string AdminSocket = "/run/caddy/admin.sock";

    [Fact]
    public void Caddy_admin_api_listens_only_on_the_unix_socket_with_an_explicit_mode()
    {
        var caddyfile = StripComments(Read(CaddyfilePath));
        var adminLines = caddyfile.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("admin ", StringComparison.Ordinal)).ToList();

        Assert.Equal([$"admin unix/{AdminSocket}|0660"], adminLines);
        Assert.DoesNotContain("2019", caddyfile);   // never a TCP address
    }

    [Fact]
    public void Caddy_admin_socket_path_is_identical_on_the_host_in_the_container_and_in_the_runtime_manager()
    {
        var caddy = ServiceBlock(Read(Compose), "caddy");

        // Host directory and container directory are the same path: /run/caddy.
        Assert.Contains("- /run/caddy:/run/caddy", caddy);
        Assert.Equal(AdminSocket, new RuntimeOptions().CaddyAdminSocket);
        Assert.Contains($"unix/{AdminSocket}", Read(CaddyfilePath));
        Assert.Equal("/run/caddy", AdminSocket[..AdminSocket.LastIndexOf('/')]);   // not Path.*: Windows would use backslashes
    }

    [Fact]
    public void Caddy_admin_socket_directory_is_mounted_into_no_other_container_and_not_published()
    {
        var compose = StripComments(Read(Compose));

        // Exactly one mount line (host:container, so the path appears twice on that one line), and it is Caddy's.
        Assert.Single(compose.Split('\n'), l => l.Contains("/run/caddy", StringComparison.Ordinal));
        Assert.Contains("- /run/caddy:/run/caddy", ServiceBlock(Read(Compose), "caddy"));
        Assert.DoesNotContain("caddy_admin_socket", compose);   // a named volume would hide the socket from the host
        Assert.DoesNotContain("2019", compose);                 // never published
        Assert.DoesNotContain("/run/caddy", ServiceBlock(Read(Compose), "postgres"));
    }

    [Fact]
    public void Tmpfiles_creates_the_socket_directory_root_awid_runtime_setgid_with_no_access_for_others()
    {
        var entries = Lines(Read("deploy-vm/awid-deploy.tmpfiles.conf")).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToDictionary(p => p[1]);
        Assert.Equal(["/run/caddy", "/run/awid-runtime", "/var/lib/awid-deploy", "/var/lib/awid-deploy/keys", "/var/lib/awid-deploy/cert", "/var/lib/awid-deploy/sources"], entries.Keys.ToList());

        var parts = entries["/run/caddy"];
        Assert.Equal("d", parts[0]);
        Assert.Equal("2750", parts[2]);           // setgid + rwx owner, r-x group (connect only), nothing for others
        Assert.Equal("root", parts[3]);
        Assert.Equal("awid-runtime", parts[4]);
        Assert.Equal('0', parts[2][^1]);
        Assert.Equal("awid-runtime", Words(Unit("deploy-vm/awid-runtime.service"), "Group").Single());
    }

    [Fact]
    public void Tmpfiles_creates_the_runtime_api_socket_directory_owned_by_the_service_and_shared_with_the_deploy_api_group()
    {
        var entry = Lines(Read("deploy-vm/awid-deploy.tmpfiles.conf")).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Single(p => p[1] == "/run/awid-runtime");
        var unit = Unit("deploy-vm/awid-runtime.service");

        Assert.Equal("d", entry[0]);
        Assert.Equal("2750", entry[2]);                                        // setgid, nothing for others
        Assert.Equal(Words(unit, "User").Single(), entry[3]);                  // the service creates the socket, so it owns the directory
        Assert.Equal("awid-deploy", entry[4]);                                 // the Deploy API's group
        Assert.Contains("awid-deploy", Words(unit, "SupplementaryGroups"));
        Assert.Equal('0', entry[2][^1]);
    }

    [Fact]
    public void The_runtime_socket_path_is_the_same_in_every_component_and_never_directly_in_run()
    {
        const string path = "/run/awid-runtime/awid-runtime.sock";
        Assert.Equal(path, new RuntimeOptions().RuntimeSocketPath);
        Assert.Equal(path, new Awid.Deploy.DeployOptions().RuntimeSocketPath);
        // The tmpfiles directory is the socket's parent: an unprivileged service cannot create files directly in /run.
        Assert.Equal(Path.GetDirectoryName(path)!.Replace('\\', '/'), "/run/awid-runtime");
        Assert.Contains("/run/awid-runtime", Lines(Read("deploy-vm/awid-deploy.tmpfiles.conf")).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]));
        foreach (var doc in new[] { Architecture, Runbook, "docs/deploy-implementation-plan.md" })
            Assert.DoesNotContain("/var/run/awid-runtime.sock", Read(doc));   // the old location: not creatable by the service
    }

    [Fact]
    public void Only_the_runtime_manager_account_belongs_to_the_group_that_owns_the_admin_socket()
    {
        var runbook = Read(Runbook);
        // "sudo useradd ... \ --gid <primary> --groups <supplementary> <name>"
        var users = Regex.Matches(runbook, @"--gid (\S+) --groups (\S+) (awid-[a-z-]+)\n")
            .ToDictionary(m => m.Groups[3].Value, m => (Primary: m.Groups[1].Value, Supplementary: m.Groups[2].Value.Split(',')));

        Assert.Contains("groupadd --system awid-runtime", runbook);
        // Deploy API: primary awid-deploy-api, supplementary awid-deploy only — no awid-runtime (Caddy admin socket)
        // and no docker (Docker socket).
        Assert.Equal("awid-deploy-api", users["awid-deploy-api"].Primary);
        Assert.Equal(["awid-deploy"], users["awid-deploy-api"].Supplementary);
        // Runtime Manager: primary awid-runtime owns the admin socket directory; docker gives it the Docker socket.
        Assert.Equal("awid-runtime", users["awid-runtime"].Primary);
        Assert.Equal(["docker", "awid-deploy"], users["awid-runtime"].Supplementary);
    }

    // ---- 7. Compose, Caddyfile, environment example ---------------------------------------------------------------------

    [Fact]
    public void Compose_publishes_only_caddy_80_and_443_publicly_and_postgres_on_the_loopback_only()
    {
        var compose = Read(Compose);
        var postgres = ServiceBlock(compose, "postgres");
        var caddy = ServiceBlock(compose, "caddy");

        Assert.Contains("ports: [\"127.0.0.1:5432:5432\"]", postgres);   // the Deploy API runs on the host: loopback only, never all addresses (DeployApiNetworkTests pins the rest)
        Assert.Contains("ports: [\"80:80\", \"443:443\"]", caddy);
        Assert.Contains("image: postgres:18", postgres);
        Assert.Matches(@"networks:\s+infra-net:\s+ipv4_address: 172\.30\.0\.3", postgres);   // fixed addresses: the host firewall names Caddy's
        Assert.Matches(@"networks:\s+infra-net:\s+ipv4_address: 172\.30\.0\.2", caddy);
    }

    [Fact]
    public void Compose_project_and_service_name_match_the_container_name_the_runtime_manager_expects()
    {
        var compose = Read(Compose);

        Assert.Contains("\nname: awid-deploy\n", compose);
        Assert.DoesNotContain("container_name:", compose);   // so the default <project>-<service>-1 applies
        Assert.Equal("awid-deploy-caddy-1", new RuntimeOptions().CaddyContainerName);
    }

    [Fact]
    public void Every_variable_the_compose_file_and_caddyfile_use_is_documented_in_the_env_example()
    {
        var example = Read("deploy-vm/.env.example");
        var documented = Regex.Matches(example, @"^([A-Z][A-Z0-9_]*)=", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToHashSet();
        var composeVars = Regex.Matches(StripComments(Read(Compose)), @"\$\{([A-Z][A-Z0-9_]*)").Select(m => m.Groups[1].Value).Distinct();
        var caddyVars = Regex.Matches(StripComments(Read(CaddyfilePath)), @"\{\$([A-Z][A-Z0-9_]*)\}").Select(m => m.Groups[1].Value).Distinct().ToList();

        foreach (var variable in composeVars) Assert.Contains(variable, documented);
        // Every variable the Caddyfile reads is passed into the Caddy container by compose.
        var caddyEnvironment = ServiceBlock(Read(Compose), "caddy");
        foreach (var variable in caddyVars) Assert.Contains($"{variable}:", caddyEnvironment);
    }

    [Fact]
    public void Env_example_contains_no_secret_values()
    {
        var example = Read("deploy-vm/.env.example");

        foreach (Match m in Regex.Matches(example, @"^([A-Z][A-Z0-9_]*(PASSWORD|TOKEN|SECRET)[A-Z0-9_]*)=(.*)$", RegexOptions.Multiline))
        {
            Assert.True(m.Groups[3].Value.Trim().Length == 0, $"{m.Groups[1].Value} must be empty in .env.example");
        }
    }

    [Fact]
    public void Caddyfile_serves_the_wildcard_via_dns_challenge_without_embedding_a_token_and_hides_request_details_in_logs()
    {
        var caddyfile = StripComments(Read(CaddyfilePath));

        Assert.Contains("*.{$DEPLOY_DOMAIN}", caddyfile);
        Assert.Contains("dns cloudflare {$CLOUDFLARE_API_TOKEN}", caddyfile);
        Assert.Contains("request>headers delete", caddyfile);
        Assert.Contains("request>uri delete", caddyfile);
    }

    [Fact]
    public void Caddy_image_build_pins_the_same_caddy_version_everywhere_and_the_plugin()
    {
        var dockerfile = Read("deploy-vm/caddy.Dockerfile");
        var versions = Regex.Matches(dockerfile, @"caddy:(\d+\.\d+\.\d+)(-builder)?|xcaddy build v(\d+\.\d+\.\d+)")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Value).Distinct().ToList();

        Assert.Single(versions);
        Assert.Matches(@"github\.com/caddy-dns/cloudflare@v\d+\.\d+\.\d+", dockerfile);
    }

    // ---- 8. systemd units, install script ---------------------------------------------------------------------------------

    [Fact]
    public void Runtime_unit_is_unprivileged_waits_for_docker_and_the_firewall_and_fails_closed()
    {
        var unit = Unit("deploy-vm/awid-runtime.service");

        Assert.Equal(["notify"], unit["Type"]);
        Assert.Equal(["awid-runtime"], unit["User"]);
        Assert.Equal(["true"], unit["NoNewPrivileges"]);
        Assert.Contains("docker", Words(unit, "SupplementaryGroups"));
        Assert.Contains("awid-deploy", Words(unit, "SupplementaryGroups"));
        foreach (var key in new[] { "After", "Requires" })
        {
            Assert.Contains("docker.service", Words(unit, key));
            Assert.Contains("awid-docker-firewall.service", Words(unit, key));   // the M0 firewall unit still gates the start (Requires=)
        }
        // The VERIFIER is ordered before and wanted, not required: the Runtime Manager's own in-process check of its status is the authoritative gate
        // (it exits non-zero while the verdict is bad and Restart=on-failure retries), so a verifier that failed once at boot cannot leave the unit
        // "dependency failed" and never retried.
        Assert.Contains("awid-firewall-verify.service", Words(unit, "After"));
        Assert.Contains("awid-firewall-verify.service", Words(unit, "Wants"));
        Assert.DoesNotContain("awid-firewall-verify.service", Words(unit, "Requires"));
        Assert.DoesNotContain("awid-firewall-verify.service", Words(unit, "BindsTo"));
        Assert.Contains("awid-firewall-verify.timer", Words(unit, "Wants"));
        Assert.Equal(["on-failure"], unit["Restart"]);   // the retry that recovers a start refused because the verdict was bad
        // RestartMaxDelaySec only takes effect together with RestartSteps.
        Assert.True(!unit.ContainsKey("RestartMaxDelaySec") || unit.ContainsKey("RestartSteps"));
    }

    [Fact]
    public void Runtime_unit_start_timeout_is_longer_than_the_start_up_budget_so_systemd_never_kills_a_legitimate_check()
    {
        // The Runtime Manager signals READY only after its pre-flight checks (firewall, quota, reconciliation); they may take up to
        // RuntimeOptions.StartupTimeout. systemd's default start timeout is 90 s, which is SHORTER than that budget.
        var unit = Unit("deploy-vm/awid-runtime.service");
        Assert.True(unit.ContainsKey("TimeoutStartSec"), "TimeoutStartSec must be set explicitly");
        var text = Assert.Single(unit["TimeoutStartSec"]);
        Assert.Matches(@"^\d+s?$", text);
        var seconds = int.Parse(text.TrimEnd('s'));

        Assert.Equal(180, seconds);   // the approved value
        var budget = new Awid.Runtime.RuntimeOptions().StartupTimeout;
        Assert.True(TimeSpan.FromSeconds(seconds) > budget, $"TimeoutStartSec ({seconds} s) must exceed the start-up budget ({budget.TotalSeconds:0} s)");
        Assert.True(budget > TimeSpan.FromSeconds(90), "the budget exists because systemd's 90 s default is too short; if it shrinks, revisit this");
    }

    [Fact]
    public void Runtime_unit_loads_the_registry_credential_as_a_systemd_credential_and_embeds_no_secret()
    {
        var unit = Unit("deploy-vm/awid-runtime.service");
        var load = Assert.Single(unit["LoadCredential"]);
        Assert.Equal("acr-credential:/etc/awid/acr-credential", load);
        // The Runtime Manager reads $CREDENTIALS_DIRECTORY/<its configured credential name>: the two must agree.
        Assert.Equal(load.Split(':')[0], new Awid.Runtime.RuntimeOptions().RegistryCredentialName);

        var text = Read("deploy-vm/awid-runtime.service") + Read("deploy-vm/runtime.env.example");
        Assert.DoesNotMatch(@"(?im)^\s*[^#\n]*(password|secret|token)\s*=\s*\S+", text);
        Assert.DoesNotContain("sha256:" + new string('0', 64), text);   // no placeholder digest that could be installed by mistake
    }

    [Fact]
    public void The_env_example_installs_no_default_that_would_start_the_runtime_without_the_operators_decisions()
    {
        var text = Read("deploy-vm/runtime.env.example");
        // The registry placeholder is deliberately not a valid hostname (upper case): installing the file unchanged makes the Runtime Manager refuse to start.
        var host = Regex.Match(text, @"(?m)^Runtime__AcrHostname=(.+)$").Groups[1].Value;
        Assert.NotNull(Awid.Runtime.ImageReference.HostnameProblem(host));
        // No capacity numbers and no BusyBox digest are invented: they are comments for the operator.
        foreach (var key in new[] { "Runtime__QuotaTestImage", "Runtime__Capacity__MaxTenants", "Runtime__Capacity__MaxTotalMemoryMb", "Runtime__Capacity__MaxTotalCpuCores", "Runtime__Capacity__MaxTotalDiskMb", "Runtime__CapacityMode" })
            Assert.DoesNotMatch($@"(?m)^{key}=", text);
        Assert.Contains("busybox@sha256:<", text);   // the documented placeholder, not a digest
    }

    [Fact]
    public void Daemon_config_matches_the_intended_docker_29_deployment()
    {
        var config = DaemonConfig();
        // Docker 29 would default to the containerd image store, where --storage-opt size (the disk quota) is not available. The live host already
        // runs with it off; the repository file must say so too, or a fresh install would silently differ.
        Assert.False(config.GetProperty("features").GetProperty("containerd-snapshotter").GetBoolean());

        // docker0 is pinned: nothing may depend on where the daemon happens to place the default bridge.
        var bip = Cidr.Parse(config.GetProperty("bip").GetString()!);
        Assert.Equal("172.17.0.1/16", config.GetProperty("bip").GetString());
        Assert.Equal(Cidr.Parse(Docker0Default), bip);
        foreach (var pool in config.GetProperty("default-address-pools").EnumerateArray())
            Assert.False(bip.Overlaps(Cidr.Parse(pool.GetProperty("base").GetString()!)), "bip overlaps a tenant address pool");
        Assert.False(bip.Overlaps(Cidr.Parse("172.30.0.0/24")), "bip overlaps infra-net");
        Assert.False(bip.Overlaps(Cidr.Parse("172.31.0.0/16")), "bip overlaps the tenant pool");
        // The Runtime Manager only ever routes to the tenant pool, which therefore must not contain docker0.
        Assert.False(Cidr.Parse(new Awid.Runtime.RuntimeOptions().TenantAddressPool).Overlaps(bip));
    }

    [Fact]
    public void Runtime_unit_grants_no_network_capability()
    {
        // The Runtime Manager must never hold CAP_NET_ADMIN: firewall verification is done by the root-owned verifier unit.
        var text = Read("deploy-vm/awid-runtime.service");
        Assert.DoesNotContain("CAP_NET_ADMIN", text);
        Assert.DoesNotContain("CAP_SYS_ADMIN", text);
        Assert.DoesNotContain("AmbientCapabilities", text);
        Assert.DoesNotContain("iptables", text);
    }

    [Fact]
    public void Verifier_unit_is_a_root_oneshot_ordered_before_the_runtime_manager_with_a_status_directory()
    {
        var unit = Unit("deploy-vm/awid-firewall-verify.service");

        Assert.Equal(["oneshot"], unit["Type"]);
        Assert.Equal(["root"], unit["User"]);
        Assert.Contains("awid-runtime.service", Words(unit, "Before"));
        Assert.Contains("awid-docker-firewall.service", Words(unit, "After"));
        Assert.Contains("docker.service", Words(unit, "After"));
        Assert.Contains("ufw.service", Words(unit, "After"));                  // ufw's chains must exist before the host-input check
        Assert.Equal(["/usr/local/sbin/awid-firewall-verify.sh"], unit["ExecStart"]);
        Assert.Equal(["awid-firewall"], unit["RuntimeDirectory"]);             // /run/awid-firewall, the status file's directory
        Assert.Equal(["0755"], unit["RuntimeDirectoryMode"]);                  // readable by the Runtime Manager, writable by root only
        Assert.Equal(["yes"], unit["RuntimeDirectoryPreserve"]);
        Assert.Equal(["true"], unit["NoNewPrivileges"]);
        Assert.False(unit.ContainsKey("RemainAfterExit"));                     // so the timer can re-run it
        Assert.DoesNotContain("iptables-restore", Read("deploy-vm/awid-firewall-verify.service"));
    }

    [Fact]
    public void Verifier_timer_reruns_the_verifier_more_often_than_the_status_goes_stale()
    {
        var timer = Read("deploy-vm/awid-firewall-verify.timer");
        var interval = int.Parse(Regex.Match(timer, @"^OnUnitActiveSec=(\d+)s$", RegexOptions.Multiline).Groups[1].Value);

        Assert.True(interval * 3 <= new RuntimeOptions().FirewallStatusMaxAge.TotalSeconds, "at least three runs fit into the maximum status age");
        Assert.Contains("OnBootSec=", timer);
        Assert.Contains("WantedBy=timers.target", timer);
    }

    [Fact]
    public void The_m0_unit_files_that_are_installed_on_the_vm_were_not_modified_by_m1()
    {
        // Their installed copies are compared by hash in the M0 install script's verification; M1 adds units, it does not edit these.
        var preload = Read("deploy-vm/awid-docker-firewall-preload.service");
        var post = Read("deploy-vm/awid-docker-firewall.service");
        Assert.DoesNotContain("awid-firewall-verify", preload + post + Read("deploy-vm/awid-docker-service-dropin.conf"));
    }

    private const string PreloadUnit = "awid-docker-firewall-preload.service";
    private const string PostUnit = "awid-docker-firewall.service";
    private const string RuntimeUnit = "awid-runtime.service";
    private const string DropIn = "deploy-vm/awid-docker-service-dropin.conf";

    private static readonly string[] LoadCommands =
    [
        "/usr/sbin/iptables-restore --noflush /etc/awid/firewall/docker-user.v4.rules",
        "/usr/sbin/ip6tables-restore --noflush /etc/awid/firewall/docker-user.v6.rules",
    ];

    [Fact]
    public void Firewall_unit_reapplies_the_rules_after_docker_has_started_and_before_the_runtime_manager()
    {
        var unit = Unit($"deploy-vm/{PostUnit}");

        Assert.Equal(["oneshot"], unit["Type"]);
        Assert.Equal(["yes"], unit["RemainAfterExit"]);
        Assert.Contains("docker.service", Words(unit, "After"));       // runs only after Docker is up (Type=notify READY)
        Assert.Contains("docker.service", Words(unit, "Requires"));
        Assert.Contains("docker.service", Words(unit, "PartOf"));      // explicit stop/restart of Docker propagates
        Assert.Contains(RuntimeUnit, Words(unit, "Before"));
        Assert.DoesNotContain("docker.service", Words(unit, "Before")); // would be a cycle with After=
        Assert.Equal(LoadCommands, unit["ExecStart"]);
        // Wanted by Docker itself, so ANY start of Docker (not only a propagated restart) pulls it in; and enabled at boot.
        Assert.Contains("docker.service", Words(unit, "WantedBy"));
        Assert.Contains("multi-user.target", Words(unit, "WantedBy"));
    }

    [Fact]
    public void Preload_unit_runs_before_docker_without_depending_on_it_so_no_container_starts_unfiltered_at_boot()
    {
        var unit = Unit($"deploy-vm/{PreloadUnit}");

        Assert.Equal(["oneshot"], unit["Type"]);
        Assert.Equal(["yes"], unit["RemainAfterExit"]);
        Assert.Contains("docker.service", Words(unit, "Before"));
        // Any After/Requires/BindsTo/PartOf on docker.service would make Before= an ordering cycle or start Docker early.
        foreach (var key in new[] { "After", "Requires", "BindsTo", "PartOf", "Wants" })
            Assert.DoesNotContain("docker.service", Words(unit, key));
        // docker.service "wants" it, so every start of Docker pulls it in and waits for it (Before=).
        Assert.Contains("docker.service", Words(unit, "WantedBy"));
        Assert.Equal(LoadCommands, unit["ExecStart"]);
    }

    [Fact]
    public void Both_units_load_exactly_the_same_policy()
    {
        // The pre-load and the post-start unit must never drift: a different file or flag would make the second run change
        // the policy instead of re-asserting it.
        Assert.Equal(Unit($"deploy-vm/{PreloadUnit}")["ExecStart"], Unit($"deploy-vm/{PostUnit}")["ExecStart"]);
    }

    [Fact]
    public void Docker_drop_in_reapplies_the_policy_after_dockerd_reports_ready_on_every_start_path_without_deadlock_or_coupling()
    {
        var lines = Lines(Read(DropIn));
        var unit = Unit(DropIn);

        Assert.Equal("[Service]", lines[0]);
        var command = Assert.Single(unit["ExecStartPost"]);
        // "-"        a failure to enqueue must not fail (and so take down) Docker.
        // "--no-block" is mandatory: the unit is After=docker.service, so a blocking restart issued from docker.service's
        //              own start would wait for docker.service to finish starting and deadlock.
        Assert.Equal($"-/usr/bin/systemctl --no-block restart {PostUnit}", command);
        // ExecStartPost, not ExecStartPre/ExecStart: it runs only after dockerd has finished initialising (READY).
        Assert.DoesNotContain("ExecStartPre", unit.Keys);
        Assert.DoesNotContain("ExecStart", unit.Keys);
        Assert.True(File.Exists(RepoFile($"deploy-vm/{PostUnit}")));
    }

    private static readonly string[] OrderedUnits = [PreloadUnit, PostUnit, RuntimeUnit];

    private static Dictionary<string, HashSet<string>> StartOrderGraph()
    {
        // Edge A -> B means "A is started before B". Before=X on U: U -> X. After=X on U: X -> U.
        var graph = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Edge(string first, string second)
        {
            if (!graph.TryGetValue(first, out var set)) graph[first] = set = [];
            set.Add(second);
            if (!graph.ContainsKey(second)) graph[second] = [];
        }
        foreach (var name in OrderedUnits)
        {
            var unit = Unit($"deploy-vm/{name}");
            foreach (var other in Words(unit, "Before")) Edge(name, other);
            foreach (var other in Words(unit, "After")) Edge(other, name);
        }
        return graph;
    }

    private static bool Reaches(Dictionary<string, HashSet<string>> graph, string from, string to)
    {
        var seen = new HashSet<string>();
        var queue = new Queue<string>(graph.TryGetValue(from, out var first) ? first : []);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node == to) return true;
            if (seen.Add(node) && graph.TryGetValue(node, out var next))
                foreach (var n in next) queue.Enqueue(n);
        }
        return false;
    }

    [Fact]
    public void Declared_start_order_is_preload_then_docker_then_firewall_then_runtime_manager_with_no_cycle()
    {
        var graph = StartOrderGraph();

        Assert.True(Reaches(graph, PreloadUnit, "docker.service"), "pre-load must start before Docker");
        Assert.True(Reaches(graph, "docker.service", PostUnit), "the firewall unit must start after Docker");
        Assert.True(Reaches(graph, PostUnit, RuntimeUnit), "the Runtime Manager must start after the firewall unit");
        Assert.True(Reaches(graph, PreloadUnit, RuntimeUnit));
        // A node that can reach itself is an ordering cycle, which systemd resolves by silently dropping a job.
        foreach (var node in graph.Keys)
            Assert.False(Reaches(graph, node, node), $"ordering cycle through {node}");
    }

    [Fact]
    public void Every_restore_invocation_uses_noflush_so_docker_chains_are_never_flushed()
    {
        // A plain "iptables-restore file" flushes the ENTIRE filter table, including every chain Docker maintains.
        var sources = new Dictionary<string, string>
        {
            [Script] = StripComments(Read(Script)),
            [PreloadUnit] = string.Join('\n', Lines(Read($"deploy-vm/{PreloadUnit}"))),
            [PostUnit] = string.Join('\n', Lines(Read($"deploy-vm/{PostUnit}"))),
        };
        var invoked = 0;

        foreach (var (name, text) in sources)
        {
            foreach (Match m in Regex.Matches(text, @"(?<![\w-])ip6?tables-restore(?<rest>[^\n]*)"))
            {
                var rest = m.Groups["rest"].Value;
                // Skip the tool-availability list ("for tool in iptables ip6tables-restore ...") and command -v checks.
                if (!rest.TrimStart().StartsWith('-') && !rest.TrimStart().StartsWith('"') && !rest.TrimStart().StartsWith('/')) continue;
                invoked++;
                Assert.True(rest.Contains("--noflush", StringComparison.Ordinal), $"{name}: restore without --noflush: {m.Value.Trim()}");
            }
        }
        Assert.True(invoked >= 6, "expected the script (check, apply, install) and both units to invoke the restore tools");
    }

    [Fact]
    public void Install_script_installs_the_whole_lifecycle_and_does_not_restart_docker()
    {
        var script = StripComments(Read(Script));

        Assert.Contains("PRELOAD_UNIT=\"awid-docker-firewall-preload.service\"", script);
        Assert.Contains("DROPIN_SRC=\"awid-docker-service-dropin.conf\"", script);
        Assert.Contains("DROPIN_DIR=\"/etc/systemd/system/docker.service.d\"", script);
        Assert.Contains("DROPIN_DST=\"${DROPIN_DIR}/awid-firewall.conf\"", script);
        Assert.Contains("systemctl enable \"${PRELOAD_UNIT}\" \"${UNIT}\"", script);
        Assert.Contains("systemctl daemon-reload", script);
        // Restarting Docker would restart every container; the operator does that deliberately in a maintenance window.
        Assert.DoesNotMatch(@"systemctl\s+(restart|stop|start)\s+""?docker(\.service)?""?(\s|$)", script);
        foreach (var file in new[] { PreloadUnit, PostUnit, "awid-docker-service-dropin.conf" })
            Assert.True(File.Exists(RepoFile($"deploy-vm/{file}")), file);
    }

    [Fact]
    public void Install_script_and_firewall_unit_agree_on_names_and_paths()
    {
        var script = StripComments(Read(Script));

        Assert.Contains("RULES_DIR=\"/etc/awid/firewall\"", script);
        Assert.Contains("UNIT=\"awid-docker-firewall.service\"", script);
        Assert.Contains("V4=\"docker-user.v4.rules\"", script);
        Assert.Contains("V6=\"docker-user.v6.rules\"", script);
        Assert.True(File.Exists(RepoFile("deploy-vm/awid-docker-firewall.service")));
    }

    [Fact]
    public void Install_script_loads_atomically_never_appends_and_does_not_snapshot_dockers_chains()
    {
        var script = StripComments(Read(Script));

        Assert.Contains("set -euo pipefail", script);
        Assert.Contains("iptables-restore --noflush", script);
        Assert.Contains("ip6tables-restore --noflush", script);
        Assert.Contains("--test", script);   // validates before changing anything
        Assert.DoesNotMatch(@"\bip6?tables\s+(-t\s+\w+\s+)?-[IAFXDPN]\b", script);   // no insert/append/flush/delete: idempotent
        Assert.DoesNotContain("netfilter-persistent", script);
        foreach (var mode in new[] { "install)", "apply)", "check)", "print)" })
        {
            Assert.Contains(mode, script);
        }
    }

    [Fact]
    public void Runbook_uses_the_install_script_modes_and_not_netfilter_persistent()
    {
        var runbook = Read(Runbook);

        Assert.Contains("deploy-vm/iptables-setup.sh install", runbook);
        Assert.Contains("deploy-vm/iptables-setup.sh check", runbook);
        Assert.DoesNotContain("apt-get install -y iptables-persistent", runbook);
        Assert.Contains("awid-deploy.tmpfiles.conf", runbook);
    }

    [Theory]
    [InlineData(Script)]
    [InlineData(V4)]
    [InlineData(V6)]
    [InlineData("deploy-vm/awid-docker-firewall.service")]
    [InlineData("deploy-vm/awid-docker-firewall-preload.service")]
    [InlineData("deploy-vm/awid-docker-service-dropin.conf")]
    [InlineData("deploy-vm/awid-runtime.service")]
    [InlineData("deploy-vm/awid-deploy.tmpfiles.conf")]
    [InlineData("deploy-vm/awid-firewall-verify.sh")]
    [InlineData("deploy-vm/awid-firewall-verify.service")]
    [InlineData("deploy-vm/awid-firewall-verify.timer")]
    [InlineData("deploy-vm/ufw/before.rules.awid")]
    [InlineData("deploy-vm/ufw/before6.rules.awid")]
    [InlineData("deploy-vm/tests/host-input-netns-test.sh")]
    public void Linux_host_files_use_lf_line_endings(string file)
    {
        // CRLF breaks iptables-restore, systemd and bash on Linux. .gitattributes enforces LF on checkout.
        Assert.DoesNotContain('\r', File.ReadAllText(RepoFile(file)));
        var attributes = File.ReadAllText(RepoFile(".gitattributes"));
        Assert.Contains("*.sh text eol=lf", attributes);
        Assert.Contains("deploy-vm/firewall/*.rules text eol=lf", attributes);
        Assert.Contains("deploy-vm/*.service text eol=lf", attributes);
        Assert.Contains("deploy-vm/*.conf text eol=lf", attributes);
        Assert.Contains("deploy-vm/*.timer text eol=lf", attributes);
        Assert.Contains("deploy-vm/ufw/* text eol=lf", attributes);
    }

    [Fact]
    public void The_installed_m0_rule_files_are_byte_identical_to_the_reviewed_versions()
    {
        // The hashes the M0 install script pinned and the live Deploy VM carries. M1 must not change these files: a changed
        // byte would make the installed rules differ from the repository and break the verifier's hash binding.
        Assert.Equal("d4343e7f5d2efc15c5baa06a62299fe5b79e83a8cd76816432c65629937d4beb", Sha256(V4));
        Assert.Equal("69fa6641d375bb9d08fcaa72721f1968e85ff79b69939125366e7fb5191d8918", Sha256(V6));

        static string Sha256(string relative) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(RepoFile(relative))));
    }

    [BashFact]
    public void Install_script_has_valid_bash_syntax()
    {
        // The script is fed on stdin so the check does not depend on how the local bash maps Windows paths.
        var psi = new ProcessStartInfo(BashFactAttribute.BashPath!, "-n")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(psi)!;
        process.StandardInput.Write(Read(Script));
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.True(process.ExitCode == 0, $"bash -n failed: {error}");
    }
}

/// <summary>Runs only when a working bash is on the PATH (always on the Linux CI job, which fails on skipped tests).</summary>
public sealed class BashFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> Resolved = new(FindWorkingBash);

    /// <summary>A bash that runs (Git Bash on Windows, /usr/bin/bash on Linux), or null.</summary>
    public static string? BashPath => Resolved.Value;

    public BashFactAttribute()
    {
        if (BashPath is null) Skip = "bash is not available; the Linux CI job runs this check.";
    }

    // Process.Start("bash") on Windows resolves C:\Windows\System32\bash.exe (the WSL launcher) before it consults
    // PATH, and that stub fails without a WSL distribution. Scan PATH ourselves and skip the system directories.
    private static string? FindWorkingBash()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var names = OperatingSystem.IsWindows() ? new[] { "bash.exe" } : ["bash"];
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (windows.Length > 0 && directory.StartsWith(windows, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var name in names)
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate) && Works(candidate)) return candidate;
            }
        }
        return null;
    }

    private static bool Works(string path)
    {
        try
        {
            var psi = new ProcessStartInfo(path, "-c \"exit 0\"") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var process = Process.Start(psi);
            return process is not null && process.WaitForExit(10_000) && process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
