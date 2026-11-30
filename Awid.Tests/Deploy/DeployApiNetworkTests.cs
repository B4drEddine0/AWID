using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Awid.Tests.Deploy;

/// <summary>
/// Where the Deploy API listens and who may reach it. The Deploy API is a host systemd service on the awid-infra bridge gateway (172.30.0.1:9090); only Caddy (172.30.0.2, a FIXED address
/// in deploy-vm/docker-compose.yml) may reach that listener; PostgreSQL is published on the host's loopback only; tenant networks reach neither. The unit tests here prove that the
/// pieces (compose, Caddyfile, the ufw snippet, the unit's configuration example) agree with each other and that the snippet allows and drops what it says, in a model of ufw's input chain.
/// REAL packets through a real iptables are sent by deploy-vm/tests/host-input-netns-test.sh (run by HostInputNetnsScriptTests in the isolated container). What neither proves: Docker 29's own
/// handling of a loopback-published port, and a running Caddy reaching a running listener: those are live gates (docs/deploy-packaging.md).
/// </summary>
public sealed class DeployApiNetworkTests
{
    private const string Gateway = "172.30.0.1";
    private const string CaddyAddress = "172.30.0.2";
    private const string PostgresAddress = "172.30.0.3";
    private const int Port = 9090;

    private static string RepoFile(string relative, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative));

    private static string Read(string relative) => File.ReadAllText(RepoFile(relative)).Replace("\r\n", "\n");

    private static string Service(string compose, string name)
    {
        var start = compose.IndexOf($"\n  {name}:", StringComparison.Ordinal);
        Assert.True(start >= 0, $"service {name} not found");
        var next = Regex.Match(compose[(start + 1)..], @"\n(  \w[\w-]*:|\w[\w-]*:)").Index;
        return compose.Substring(start, next + 1);
    }

    private static string Code(string text) => string.Join('\n', text.Split('\n').Where(l => !l.TrimStart().StartsWith('#')));

    // ---- compose ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Postgres_is_published_on_the_hosts_loopback_only_and_caddy_keeps_exactly_80_and_443()
    {
        var compose = Code(Read("deploy-vm/docker-compose.yml"));
        var postgres = Service(compose, "postgres");
        var caddy = Service(compose, "caddy");

        Assert.Contains("ports: [\"127.0.0.1:5432:5432\"]", postgres);
        Assert.Equal(["127.0.0.1:5432:5432"], Regex.Matches(postgres, @"""([^""]+:\d+:\d+)""").Select(m => m.Groups[1].Value));
        Assert.Contains("ports: [\"80:80\", \"443:443\"]", caddy);
        // Every published port in the file, anywhere: Caddy's two public ones and PostgreSQL's loopback one. Nothing bound to all addresses except 80/443.
        var published = Regex.Matches(compose, @"ports:\s*\[([^\]]*)\]").SelectMany(m => m.Groups[1].Value.Split(',')).Select(p => p.Trim().Trim('"')).ToList();
        Assert.Equal(["127.0.0.1:5432:5432", "443:443", "80:80"], published.OrderBy(p => p, StringComparer.Ordinal));
        Assert.DoesNotContain("0.0.0.0", compose);
        Assert.DoesNotContain("5432:5432\"", compose.Replace("127.0.0.1:5432:5432\"", ""));   // no second, unqualified mapping of 5432
        Assert.Matches(@"(?m)^\s+ports:\s*\[""127\.0\.0\.1:5432:5432""\]", postgres);
        Assert.DoesNotMatch(@"expose:|network_mode:\s*host|- ""?\d+:\d+", compose);              // no other publication route, never the host network
    }

    [Fact]
    public void Caddy_and_postgres_have_fixed_addresses_inside_the_subnet_and_apart_from_the_gateway()
    {
        var compose = Code(Read("deploy-vm/docker-compose.yml"));

        Assert.Matches($@"caddy:[\s\S]*?infra-net:\s+ipv4_address: {Regex.Escape(CaddyAddress)}\b", compose);
        Assert.Matches($@"postgres:[\s\S]*?infra-net:\s+ipv4_address: {Regex.Escape(PostgresAddress)}\b", compose);
        var subnet = Cidr("172.30.0.0/24");
        Assert.Contains("config: [{ subnet: 172.30.0.0/24 }]", compose);
        // Docker's default gateway for a /24 is the first host address: the host's address on the bridge, where the Deploy API listens.
        Assert.Equal(Gateway, "172.30.0.1");
        Assert.Equal(subnet.Network + 1, ToUInt(Gateway));
        foreach (var fixedAddress in new[] { CaddyAddress, PostgresAddress })
        {
            Assert.True(subnet.Contains(fixedAddress), $"{fixedAddress} is not in the subnet");
            Assert.NotEqual(Gateway, fixedAddress);
            Assert.True(ToUInt(fixedAddress) > subnet.Network + 1 && ToUInt(fixedAddress) < (subnet.Network | ~subnet.Mask), $"{fixedAddress} is the network or broadcast address");
        }
        Assert.Equal(2, new[] { CaddyAddress, PostgresAddress }.Distinct().Count());
    }

    [Fact]
    public void The_network_definition_is_exactly_what_the_existing_infrastructure_network_was_created_from_so_applying_compose_does_not_recreate_it()
    {
        // docker compose recreates a network whose definition changed (and stops everything attached to it). The Deploy VM's awid-deploy_infra-net was created from
        // "driver bridge + bridge name awid-infra + subnet 172.30.0.0/24" and nothing else. Measured in an isolated Docker Desktop experiment (docs/deploy-packaging.md section 5): this
        // definition applied to such a network KEEPS it (same network id; only the two containers are recreated, for their pinned addresses and PostgreSQL's loopback port), while the
        // earlier definition with ip_range and gateway REMOVED and re-created it.
        var compose = Read("deploy-vm/docker-compose.yml");
        var block = compose[compose.IndexOf("\nnetworks:\n", StringComparison.Ordinal)..compose.IndexOf("\nvolumes:", StringComparison.Ordinal)];
        var definition = string.Join('\n', block.Split('\n').Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#')));

        Assert.Equal(
            "networks:\n  infra-net:\n    driver: bridge\n    driver_opts:\n      com.docker.network.bridge.name: awid-infra\n    ipam:\n      config: [{ subnet: 172.30.0.0/24 }]",
            definition);
        var code = Code(compose);
        Assert.DoesNotContain("ip_range", code);
        Assert.DoesNotContain("gateway:", code);
        Assert.DoesNotContain("aux_addresses", code);
        Assert.DoesNotContain("internal:", code);
        Assert.DoesNotContain("enable_ipv6", code);
        Assert.DoesNotContain("labels:", Regex.Match(block, @"infra-net:[\s\S]*").Value);   // labels are part of the definition too
    }

    private sealed record Range(uint Network, uint Mask)
    {
        public bool Contains(string address) => (ToUInt(address) & Mask) == Network;
        public bool Within(Range outer) => (Network & outer.Mask) == outer.Network && Mask >= outer.Mask;
    }

    private static uint ToUInt(string address) => BitConverter.ToUInt32(IPAddress.Parse(address).GetAddressBytes().Reverse().ToArray());

    private static Range Cidr(string cidr)
    {
        var parts = cidr.Split('/');
        var mask = parts[1] == "0" ? 0u : uint.MaxValue << (32 - int.Parse(parts[1]));
        return new Range(ToUInt(parts[0]) & mask, mask);
    }

    [Fact]
    public void The_fixed_addresses_are_the_ones_the_firewall_simulations_already_assume()
    {
        // DockerUserPolicySimulationTests model Caddy at 172.30.0.2 and PostgreSQL at 172.30.0.3 on awid-infra; compose now makes that true.
        var simulation = Read("Awid.Tests/Deploy/DockerUserPolicySimulationTests.cs");
        Assert.Contains($"\"{CaddyAddress}\"", simulation);
        Assert.Contains($"\"{PostgresAddress}\", 5432", simulation);
    }

    // ---- Caddy -> Deploy API ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_only_upstream_in_the_caddyfile_is_the_deploy_api_listener_inside_the_deploy_host_handler()
    {
        var caddyfile = Code(Read("deploy-vm/Caddyfile"));

        var upstreams = Regex.Matches(caddyfile, @"reverse_proxy\s+(\S+)").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal([$"{Gateway}:{Port}"], upstreams);                                          // plain http to the host listener; TLS ends at Caddy
        Assert.Matches(@"@deploy_api \{\s+host deploy\.\{\$DEPLOY_DOMAIN\}\s+\}\s+handle @deploy_api \{\s+reverse_proxy 172\.30\.0\.1:9090\s+\}", caddyfile);
        Assert.DoesNotContain("not yet running", Read("deploy-vm/Caddyfile"));
        Assert.DoesNotContain("deploy-api:9090", caddyfile);                                     // not a container name any more
    }

    [Fact]
    public void Compose_caddyfile_unit_example_and_snippet_agree_on_the_listener()
    {
        var example = Read("deploy-vm/deploy-api.env.example");
        var snippet = Code(Read("deploy-vm/ufw/before.rules.deploy-api.awid"));

        Assert.Matches($@"(?m)^ASPNETCORE_URLS=http://{Regex.Escape(Gateway)}:{Port}$", example);
        Assert.Contains($"-d {Gateway}/32", snippet);
        Assert.Contains($"-s {CaddyAddress}/32", snippet);
        Assert.Equal(2, Regex.Matches(snippet, $"--dport {Port} ").Count);
        Assert.Contains($"{Gateway}:{Port}", Read("deploy-vm/Caddyfile"));
        // The installer's check warns on any other listen address, and names the same one.
        Assert.Contains($"http://{Gateway}:{Port}", Read("deploy-vm/package/install-package.sh"));
        // The unit does not carry an address: it comes from the environment file, which is the one place to change.
        Assert.DoesNotContain(Gateway, Read("deploy-vm/awid-deploy-api.service").Split('\n').Where(l => !l.TrimStart().StartsWith('#')).Aggregate((a, b) => a + "\n" + b));
    }

    // ---- the ufw snippet: what it allows and what it drops ----------------------------------------------------------------------------------

    private static readonly string[] SnippetRules = RulesIn("deploy-vm/ufw/before.rules.deploy-api.awid", "# >>> AWID deploy-api-input >>>", "# <<< AWID deploy-api-input <<<");
    private static readonly string[] TenantRules = RulesIn("deploy-vm/ufw/before.rules.awid", "# >>> AWID host-input >>>", "# <<< AWID host-input <<<");

    private static string[] RulesIn(string file, string start, string end)
    {
        var lines = Read(file).Split('\n');
        return lines.SkipWhile(l => l != start).Skip(1).TakeWhile(l => l != end).Where(l => l.StartsWith("-A ", StringComparison.Ordinal)).ToArray();
    }

    [Fact]
    public void The_snippet_is_exactly_one_accept_for_caddy_followed_by_one_drop_for_everyone_else_on_the_bridge()
    {
        Assert.Equal(
        [
            "-A ufw-before-input -i awid-infra -s 172.30.0.2/32 -d 172.30.0.1/32 -p tcp --dport 9090 -j ACCEPT",
            "-A ufw-before-input -i awid-infra -d 172.30.0.1/32 -p tcp --dport 9090 -j DROP",
        ], SnippetRules);
        var text = Read("deploy-vm/ufw/before.rules.deploy-api.awid");
        Assert.Equal(1, Regex.Matches(text, "# >>> AWID deploy-api-input >>>").Count);
        Assert.Equal(1, Regex.Matches(text, "# <<< AWID deploy-api-input <<<").Count);
        Assert.DoesNotContain("deploy+", string.Join('\n', SnippetRules));                          // never a tenant-bridge rule: that is the host-input block's job
        Assert.DoesNotContain("ufw6-", text);                                                       // IPv4 only: no IPv6 listener, no IPv6 on awid-infra
        Assert.Contains("NOT INSTALLED BY ANYTHING IN THIS REPOSITORY", text);
    }

    private sealed record Pkt(string In, string Src, string Dst, int Port, string State = "NEW", string Proto = "tcp");

    private static bool Match(string address, string pattern) => pattern.EndsWith("/32", StringComparison.Ordinal) ? address == pattern[..^3] : address == pattern;

    /// <summary>true = accepted, false = dropped (INPUT's policy on the Deploy VM is DROP).</summary>
    private static bool Accepted(IEnumerable<string> chain, Pkt p)
    {
        foreach (var rule in chain)
        {
            var t = rule.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool matches = true, accept = false;
            for (var i = 0; i < t.Length; i++)
            {
                switch (t[i])
                {
                    case "-A": i++; break;
                    case "-m": i++; break;
                    case "-i": { var pat = t[++i]; matches &= pat.EndsWith('+') ? p.In.StartsWith(pat[..^1], StringComparison.Ordinal) : p.In == pat; break; }
                    case "-s": matches &= Match(p.Src, t[++i]); break;
                    case "-d": matches &= Match(p.Dst, t[++i]); break;
                    case "-p": matches &= p.Proto == t[++i]; break;
                    case "--dport": matches &= p.Port == int.Parse(t[++i]); break;
                    case "--ctstate": matches &= t[++i].Split(',').Contains(p.State); break;
                    case "--ctdir": i++; matches &= false; break;                                         // REPLY only: these packets are all originals
                    case "-j": accept = t[++i] == "ACCEPT"; break;
                    default: throw new NotSupportedException($"{t[i]} in {rule}");
                }
            }
            if (matches) return accept;
        }
        return false;
    }

    // ufw's input chain behind the AWID blocks, as measured on the Deploy VM (docs/deploy-vm-setup.md): loopback, conntrack, ssh/http/https.
    private static readonly string[] UfwTail =
    [
        "-A ufw-before-input -i lo -j ACCEPT",
        "-A ufw-before-input -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT",
        "-A ufw-before-input -m conntrack --ctstate INVALID -j DROP",
        "-A ufw-before-input -p tcp --dport 22 -j ACCEPT",
        "-A ufw-before-input -p tcp --dport 80 -j ACCEPT",
        "-A ufw-before-input -p tcp --dport 443 -j ACCEPT",
    ];

    private static List<string> WithBothBlocks => [.. TenantRules, .. SnippetRules, .. UfwTail];

    [Fact]
    public void Caddy_on_the_bridge_reaches_the_listener_and_the_control_without_the_snippet_does_not()
    {
        var caddy = new Pkt("awid-infra", CaddyAddress, Gateway, Port);

        Assert.True(Accepted(WithBothBlocks, caddy));
        Assert.True(Accepted(WithBothBlocks, caddy with { State = "ESTABLISHED" }));                // later packets of the same flow
        Assert.False(Accepted([.. TenantRules, .. UfwTail], caddy));                                // CONTROL: ufw's policy is deny without the snippet
    }

    [Theory]
    [InlineData("awid-infra", PostgresAddress, Gateway, 9090, "PostgreSQL's address")]
    [InlineData("awid-infra", "172.30.0.77", Gateway, 9090, "a dynamically assigned infra container")]
    [InlineData("awid-infra", CaddyAddress, Gateway, 5432, "Caddy to another port")]
    [InlineData("awid-infra", CaddyAddress, Gateway, 9091, "Caddy to the next port")]
    [InlineData("awid-infra", CaddyAddress, "172.30.0.3", 9090, "Caddy to another address")]
    [InlineData("eth0", CaddyAddress, Gateway, 9090, "Caddy's address forged on the public NIC")]
    [InlineData("eth0", "203.0.113.9", Gateway, 9090, "the internet")]
    [InlineData("eth0", "203.0.113.9", "10.1.2.3", 9090, "the internet to the NIC address")]
    [InlineData("deploy-aaaa1111", "172.31.1.3", Gateway, 9090, "tenant A to the infra gateway address")]
    [InlineData("deploy-bbbb2222", "172.31.2.3", Gateway, 9090, "tenant B to the infra gateway address")]
    [InlineData("deploy-aaaa1111", "172.31.1.3", "172.31.1.1", 9090, "tenant A to its own gateway")]
    [InlineData("deploy-aaaa1111", CaddyAddress, Gateway, 9090, "Caddy's address forged by a tenant")]
    [InlineData("deploy-aaaa1111", "172.31.1.2", Gateway, 9090, "Caddy's tenant-bridge address")]
    [InlineData("deploy-ffffffff", "172.31.9.9", Gateway, 9090, "any tenant bridge")]
    public void Everything_else_is_dropped(string inInterface, string src, string dst, int port, string who)
    {
        Assert.False(Accepted(WithBothBlocks, new Pkt(inInterface, src, dst, port)), who);
        Assert.False(Accepted(WithBothBlocks, new Pkt(inInterface, src, dst, port, "ESTABLISHED")) && inInterface.StartsWith("deploy", StringComparison.Ordinal), $"{who}: an established tenant flow");
    }

    [Fact]
    public void A_sloppy_ufw_allow_for_the_port_does_not_open_the_listener_to_infra_or_tenants()
    {
        var sloppy = new List<string>([.. TenantRules, .. SnippetRules, "-A ufw-before-input -p tcp --dport 9090 -j ACCEPT", .. UfwTail]);

        Assert.True(Accepted(sloppy, new Pkt("awid-infra", CaddyAddress, Gateway, Port)));
        Assert.False(Accepted(sloppy, new Pkt("awid-infra", PostgresAddress, Gateway, Port)));      // the explicit drop sits before the sloppy accept
        Assert.False(Accepted(sloppy, new Pkt("deploy-aaaa1111", "172.31.1.3", Gateway, Port)));    // the tenant block sits before everything
    }

    [Fact]
    public void The_snippets_order_keeps_the_tenant_protection_first_and_ufws_own_rules_last()
    {
        var chain = WithBothBlocks;

        Assert.Equal(TenantRules, chain.Take(2));                                                   // the two rules the firewall verifier pins stay the first two
        Assert.Equal(SnippetRules, chain.Skip(2).Take(2));
        Assert.Equal(UfwTail, chain.Skip(4));
        Assert.Equal(2, TenantRules.Length);
        Assert.All(TenantRules, r => Assert.Contains("-i deploy+", r));
    }

    [Fact]
    public void The_tenant_protection_snippet_and_the_m0_rule_files_are_untouched()
    {
        // Pinned independently of the other tests: the M0 DOCKER-USER files by hash, and the host-input snippet still exactly the two tenant rules.
        Assert.Equal("d4343e7f5d2efc15c5baa06a62299fe5b79e83a8cd76816432c65629937d4beb", Sha("deploy-vm/firewall/docker-user.v4.rules"));
        Assert.Equal("69fa6641d375bb9d08fcaa72721f1968e85ff79b69939125366e7fb5191d8918", Sha("deploy-vm/firewall/docker-user.v6.rules"));
        Assert.Equal(
        [
            "-A ufw-before-input -i deploy+ -m conntrack --ctstate RELATED,ESTABLISHED --ctdir REPLY -j ACCEPT",
            "-A ufw-before-input -i deploy+ -j DROP",
        ], TenantRules);
        Assert.DoesNotContain("9090", Read("deploy-vm/firewall/docker-user.v4.rules").Split('\n').Where(l => l.StartsWith("-A ", StringComparison.Ordinal)).Aggregate("", (a, b) => a + b));
    }

    private static string Sha(string relative) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(RepoFile(relative))));

    // ---- the compose tool places the second block right after the first ------------------------------------------------------------------------

    [LinuxBashFact]
    public void The_compose_tool_adds_the_listener_block_after_the_tenant_block_for_ipv4_only_and_removes_it_when_the_snippet_is_absent()
    {
        var work = Directory.CreateTempSubdirectory("awid-compose-dapi-").FullName;
        try
        {
            string Stock(string chain) => $"*filter\n:{chain} - [0:0]\n# End required lines\n\n# allow all on loopback\n-A {chain} -i lo -j ACCEPT\nCOMMIT\n";
            Directory.CreateDirectory(Path.Combine(work, "ufw")); Directory.CreateDirectory(Path.Combine(work, "snip-all")); Directory.CreateDirectory(Path.Combine(work, "snip-one"));
            File.WriteAllText(Path.Combine(work, "ufw", "before.rules"), Stock("ufw-before-input"));
            File.WriteAllText(Path.Combine(work, "ufw", "before6.rules"), Stock("ufw6-before-input"));
            foreach (var f in new[] { "before.rules.awid", "before6.rules.awid" }) { File.Copy(RepoFile("deploy-vm/ufw/" + f), Path.Combine(work, "snip-all", f)); File.Copy(RepoFile("deploy-vm/ufw/" + f), Path.Combine(work, "snip-one", f)); }
            File.Copy(RepoFile("deploy-vm/ufw/before.rules.deploy-api.awid"), Path.Combine(work, "snip-all", "before.rules.deploy-api.awid"));

            (int Exit, string Output) Compose(string ufw, string snippets, string outDir)
            {
                var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                foreach (var a in new[] { RepoFile("deploy-vm/m1-host-input-compose.sh"), "--ufw-dir", ufw, "--snippet-dir", snippets, "--out", outDir }) start.ArgumentList.Add(a);
                using var p = Process.Start(start)!;
                var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                return (p.ExitCode, o);
            }

            var first = Compose(Path.Combine(work, "ufw"), Path.Combine(work, "snip-all"), Path.Combine(work, "out1"));
            Assert.True(first.Exit == 0, first.Output);
            var v4 = File.ReadAllText(Path.Combine(work, "out1", "before.rules"));
            var rules = v4.Split('\n').Where(l => l.StartsWith("-A ufw-before-input ", StringComparison.Ordinal)).ToList();
            Assert.Equal([.. TenantRules, .. SnippetRules, "-A ufw-before-input -i lo -j ACCEPT"], rules);   // tenant protection, then the listener rules, then ufw's own
            Assert.DoesNotContain("deploy-api-input", File.ReadAllText(Path.Combine(work, "out1", "before6.rules")));

            // Composing the composed file again changes nothing.
            Directory.CreateDirectory(Path.Combine(work, "ufw2"));
            File.Copy(Path.Combine(work, "out1", "before.rules"), Path.Combine(work, "ufw2", "before.rules")); File.Copy(Path.Combine(work, "out1", "before6.rules"), Path.Combine(work, "ufw2", "before6.rules"));
            Assert.Equal(0, Compose(Path.Combine(work, "ufw2"), Path.Combine(work, "snip-all"), Path.Combine(work, "out2")).Exit);
            Assert.Equal(v4, File.ReadAllText(Path.Combine(work, "out2", "before.rules")));

            // Without the snippet the listener block is removed again and only the tenant block remains.
            var third = Compose(Path.Combine(work, "ufw2"), Path.Combine(work, "snip-one"), Path.Combine(work, "out3"));
            Assert.True(third.Exit == 0, third.Output);
            Assert.DoesNotContain("deploy-api-input", File.ReadAllText(Path.Combine(work, "out3", "before.rules")));
            Assert.Equal(2, File.ReadAllText(Path.Combine(work, "out3", "before.rules")).Split('\n').Count(l => l.StartsWith("-A ufw-before-input ", StringComparison.Ordinal) && l.Contains("-i deploy+")));
        }
        finally { try { Directory.Delete(work, true); } catch (IOException) { } }
    }

    [LinuxBashFact]
    public void The_compose_tool_refuses_a_listener_snippet_that_contains_a_tenant_rule_or_the_wrong_number_of_rules()
    {
        var work = Directory.CreateTempSubdirectory("awid-compose-dapi2-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(work, "ufw")); Directory.CreateDirectory(Path.Combine(work, "snip"));
            foreach (var (file, chain) in new[] { ("before.rules", "ufw-before-input"), ("before6.rules", "ufw6-before-input") })
                File.WriteAllText(Path.Combine(work, "ufw", file), $"*filter\n:{chain} - [0:0]\n# End required lines\n\n-A {chain} -i lo -j ACCEPT\nCOMMIT\n");
            foreach (var f in new[] { "before.rules.awid", "before6.rules.awid" }) File.Copy(RepoFile("deploy-vm/ufw/" + f), Path.Combine(work, "snip", f));

            (int Exit, string Output) Run(string snippetBody, string outName)
            {
                File.WriteAllText(Path.Combine(work, "snip", "before.rules.deploy-api.awid"), snippetBody);
                var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                foreach (var a in new[] { RepoFile("deploy-vm/m1-host-input-compose.sh"), "--ufw-dir", Path.Combine(work, "ufw"), "--snippet-dir", Path.Combine(work, "snip"), "--out", Path.Combine(work, outName) }) start.ArgumentList.Add(a);
                using var p = Process.Start(start)!;
                var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd(); p.WaitForExit();
                return (p.ExitCode, output);
            }

            const string S = "# >>> AWID deploy-api-input >>>", E = "# <<< AWID deploy-api-input <<<";
            var tenantRule = Run($"{S}\n-A ufw-before-input -i deploy+ -j ACCEPT\n-A ufw-before-input -i awid-infra -j DROP\n{E}\n", "o1");   // a tenant-bridge rule in the listener block
            Assert.Equal(1, tenantRule.Exit);
            Assert.Contains("must not contain tenant-bridge rules", tenantRule.Output);                                                            // refused for THAT reason, not only by a later count
            var oneRule = Run($"{S}\n-A ufw-before-input -i awid-infra -j DROP\n{E}\n", "o2");
            Assert.Equal(1, oneRule.Exit);
            Assert.Contains("exactly two rules", oneRule.Output);
            var noEnd = Run($"{S}\n-A ufw-before-input -j DROP\n-A ufw-before-input -j DROP\n", "o3");                                           // no end marker
            Assert.Equal(1, noEnd.Exit);
            Assert.Contains("exactly one marker pair", noEnd.Output);
            Assert.Equal(0, Run(Read("deploy-vm/ufw/before.rules.deploy-api.awid"), "o4").Exit);                                                   // the real one is fine
        }
        finally { try { Directory.Delete(work, true); } catch (IOException) { } }
    }

    // ---- version and SDK pin --------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_package_version_has_one_source_and_the_sdk_image_is_pinned_by_a_sha256_digest()
    {
        Assert.Equal("0.3.0", Read("deploy-vm/package/VERSION").Trim());
        var image = Read("deploy-vm/package/SDK_IMAGE").Trim();
        Assert.Matches(@"^mcr\.microsoft\.com/dotnet/sdk@sha256:[0-9a-f]{64}$", image);
        Assert.DoesNotMatch(@"sdk:\d", image);                                                      // never a floating tag
        var builder = Read("deploy-vm/package/build-in-docker.sh");
        Assert.Contains("SDK_IMAGE", builder);
        Assert.DoesNotContain("mcr.microsoft.com/dotnet/sdk:10.0\"", builder);
        Assert.Contains("VERSION", Read("deploy-vm/package/build-package.sh"));
    }

    [LinuxBashFact]
    public void Without_a_version_argument_the_builder_uses_the_version_file()
    {
        var dir = Directory.CreateTempSubdirectory("awid-ver-").FullName;
        try
        {
            string Fake(string entry, bool deploy)
            {
                var d = Path.Combine(dir, "p-" + entry); Directory.CreateDirectory(d);
                foreach (var f in new[] { entry, entry + ".dll", entry + ".deps.json", "libcoreclr.so", "libhostfxr.so", "libhostpolicy.so", "System.Private.CoreLib.dll" }) File.WriteAllText(Path.Combine(d, f), f);
                File.SetUnixFileMode(Path.Combine(d, entry), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.WriteAllText(Path.Combine(d, entry + ".runtimeconfig.json"), "{ \"runtimeOptions\": { \"includedFrameworks\": [], \"configProperties\": { \"System.Globalization.Invariant\": true } } }");
                if (deploy) File.WriteAllText(Path.Combine(d, "awid-runtime.dll"), "x");
                return d;
            }
            var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { RepoFile("deploy-vm/package/build-package.sh"), "--out", Path.Combine(dir, "out"), "--source-date-epoch", "1", "--prebuilt-runtime", Fake("awid-runtime", false), "--prebuilt-deploy", Fake("awid-deploy", true) }) start.ArgumentList.Add(a);
            using var p = Process.Start(start)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();

            Assert.True(p.ExitCode == 0, output);
            Assert.True(File.Exists(Path.Combine(dir, "out", "awid-deploy-0.3.0-linux-x64.tar.gz")));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
