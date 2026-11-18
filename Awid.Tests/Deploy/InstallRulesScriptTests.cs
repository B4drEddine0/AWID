using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Awid.Tests.Deploy;

/// <summary>
/// deploy-vm/m0-install-rules.sh is the one script that CHANGES the live Deploy VM's firewall. These static tests pin what it is
/// allowed to do: replace only the two rule files and the DOCKER-USER chains, atomically per family, from hash-pinned inputs,
/// with automatic rollback, and never restart Docker or a service, reboot, load a module, install a package or touch docker0.
/// They read the script; they do not show how it behaves on a host (that was exercised separately in a throwaway container
/// with a real iptables and stubbed docker/systemctl, and must still be proven on the Deploy VM itself by 'prepare' and the
/// post-install verification the script runs).
/// </summary>
public sealed class InstallRulesScriptTests
{
    private const string ScriptPath = "deploy-vm/m0-install-rules.sh";

    private static string Raw([CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", ScriptPath))).Replace("\r\n", "\n");

    private static string Code() => PreflightScriptTests.ExecutableText(Raw());

    [Fact]
    public void Script_contains_no_command_that_restarts_reboots_loads_installs_or_reconfigures_the_host()
    {
        var code = Code();
        (string Name, string Pattern)[] forbidden =
        [
            ("systemctl mutation", @"\bsystemctl\s+(?!show\b)\S+"),
            ("docker mutation", @"\bdocker\s+(?:rm|rmi|stop|kill|restart|start|run|create|build|pull|push|commit|cp|prune|update|rename|pause|unpause|load|save|import|login|logout|compose|(?:network|volume|image|container)\s+(?:rm|create|connect|disconnect|prune|remove))\b"),
            ("module load/unload", @"\b(?:modprobe|rmmod|insmod|depmod)\b"),
            ("sysctl write", @"\bsysctl\b"),
            ("conntrack", @"\bconntrack\b"),
            ("direct iptables change", @"(?<![-\w])ip6?tables(?:-nft|-legacy)?\s+(?:-[AIDFXNPRZ]\b|--(?:append|insert|delete|flush|new-chain|delete-chain|policy|rename-chain|replace|zero)\b)"),
            ("nft change", @"\bnft\b"),
            ("ip change", @"\bip\s+(?:-\S+\s+)*(?:link\s+(?:add|del|set)|addr(?:ess)?\s+(?:add|del|flush)|route\s+|netns\b)"),
            ("package manager", @"\b(?:apt|apt-get|aptitude|dpkg|snap|pip3?|npm|yum|dnf|rpm)\b"),
            ("power", @"\b(?:reboot|shutdown|poweroff|halt|init)\b"),
            ("recursive or forced removal", @"\brm\s+-[a-zA-Z]*r"),
            ("process control", @"\b(?:kill|killall|pkill)\s"),
            ("remote access", @"\b(?:ssh|scp|rsync|curl|wget)\s"),
            ("eval", @"\beval\b|\bsource\s"),
            ("in-place edit or tee", @"\bsed\s+-i\b|\btee\b|\bchmod\b|\bchown\b|\bmv\s+(?!-f\b)"),
        ];

        foreach (var (name, pattern) in forbidden)
            Assert.False(Regex.IsMatch(code, pattern, RegexOptions.Multiline), $"forbidden ({name}): {Regex.Match(code, pattern, RegexOptions.Multiline).Value.Trim()}");
    }

    [Fact]
    public void Docker_and_systemctl_are_used_only_for_reading_and_probing_the_caddy_container()
    {
        var code = Code();
        var raw = Raw();

        foreach (Match m in Regex.Matches(code, @"\bdocker\s+(\S+)"))
            Assert.Contains(m.Groups[1].Value, new[] { "ps", "inspect", "network", "exec" });
        foreach (Match m in Regex.Matches(code, @"\bdocker\s+network\s+(\S+)"))
            Assert.Contains(m.Groups[1].Value, new[] { "ls", "inspect" });
        // The only "docker exec" targets Caddy, with a read-only probe command.
        foreach (Match m in Regex.Matches(raw, @"^[^#\n]*docker exec[^\n]*", RegexOptions.Multiline))
            Assert.Contains("\"${CADDY}\"", m.Value, StringComparison.Ordinal);
        foreach (Match m in Regex.Matches(code, @"\bsystemctl\s+(\S+)"))
            Assert.Equal("show", m.Groups[1].Value);
    }

    [Fact]
    public void Live_rules_are_loaded_only_with_noflush_from_staged_pinned_files_or_the_rollback_files()
    {
        // Command-position restore invocations in the script text (not message strings).
        var loads = Regex.Matches(Raw(), @"^[ \t]*ip6?tables-restore\b[^\n]*$", RegexOptions.Multiline).Select(m => m.Value).ToList();
        Assert.NotEmpty(loads);

        foreach (var line in loads.Where(l => !l.Contains("--test", StringComparison.Ordinal)))
        {
            Assert.Contains("--noflush", line, StringComparison.Ordinal);
            // Either the staged file (".new", hash-verified just before) or the generated rollback files.
            Assert.Matches(@"\.new|rollback\.v[46]", line);
        }
        // Every --test run is also --noflush (the same form that will be loaded).
        Assert.All(loads.Where(l => l.Contains("--test", StringComparison.Ordinal)), l => Assert.Contains("--noflush", l, StringComparison.Ordinal));
        // No other tool loads rules.
        Assert.DoesNotContain("iptables-apply", Code(), StringComparison.Ordinal);
    }

    [Fact]
    public void Install_is_atomic_per_family_v4_then_v6_then_persist_with_a_stage_variable_driving_rollback()
    {
        var raw = Raw();
        var s4 = raw.IndexOf("STAGE=kernel_v4", StringComparison.Ordinal);
        var l4 = raw.IndexOf("iptables-restore --noflush \"${RULES_DIR}/.${V4F}.new\"", StringComparison.Ordinal);
        var s6 = raw.IndexOf("STAGE=kernel_v6", StringComparison.Ordinal);
        var l6 = raw.IndexOf("ip6tables-restore --noflush \"${RULES_DIR}/.${V6F}.new\"", StringComparison.Ordinal);
        var sp = raw.IndexOf("STAGE=persisted", StringComparison.Ordinal);
        var mv4 = raw.IndexOf("mv -f \"${RULES_DIR}/.${V4F}.new\"", StringComparison.Ordinal);
        var verified = raw.IndexOf("STAGE=verified", StringComparison.Ordinal);
        var verify = raw.IndexOf("verify_all || die", StringComparison.Ordinal);

        Assert.True(s4 > 0 && s4 < l4 && l4 < s6 && s6 < l6 && l6 < sp && sp < mv4 && mv4 < verify && verify < verified, "stage order: kernel v4, kernel v6, persist, verify, verified");
        // A single restore invocation per family in the install path: one transaction each.
        Assert.Equal(1, Regex.Matches(raw, @"^\s*iptables-restore --noflush ""\$\{RULES_DIR\}", RegexOptions.Multiline).Count);
        Assert.Equal(1, Regex.Matches(raw, @"^\s*ip6tables-restore --noflush ""\$\{RULES_DIR\}", RegexOptions.Multiline).Count);
        // Failure anywhere after 'none' and before 'verified' rolls back; HUP is ignored so a dropped session cannot interrupt it.
        Assert.Contains("trap '' HUP", raw, StringComparison.Ordinal);
        Assert.Contains("trap on_exit EXIT", raw, StringComparison.Ordinal);
        Assert.Matches(@"none \| verified\) ;;", raw);
    }

    [Fact]
    public void Inputs_are_pinned_by_sha256_and_checked_before_the_first_change_and_again_when_staged()
    {
        var raw = Raw();

        Assert.Contains("--v4-sha256", raw, StringComparison.Ordinal);
        Assert.Contains("--v6-sha256", raw, StringComparison.Ordinal);
        Assert.Contains("^[0-9a-f]{64}$", raw, StringComparison.Ordinal);
        Assert.Contains("staged files do not carry the reviewed hashes", raw, StringComparison.Ordinal);
        Assert.Contains("the hashes given now differ from those recorded by 'prepare'", raw, StringComparison.Ordinal);
        Assert.Contains("files on disk in ${RULES_DIR} carry the reviewed hashes", raw, StringComparison.Ordinal);
        // verify_src (hash + restore --test) runs before STAGE leaves 'none' in install.
        var install = raw[raw.IndexOf("cmd_install() {", StringComparison.Ordinal)..];
        Assert.True(install.IndexOf("verify_src", StringComparison.Ordinal) < install.IndexOf("STAGE=staging", StringComparison.Ordinal));
        Assert.True(install.IndexOf("preconditions", StringComparison.Ordinal) < install.IndexOf("STAGE=staging", StringComparison.Ordinal));
    }

    [Fact]
    public void Prepare_backs_up_rules_units_and_dropin_generates_rollback_from_the_live_chains_and_validates_them()
    {
        var raw = Raw();
        var prepare = raw[raw.IndexOf("cmd_prepare() {", StringComparison.Ordinal)..raw.IndexOf("cmd_install() {", StringComparison.Ordinal)];

        foreach (var token in new[]
                 {
                     "cp -a \"${RULES_DIR}\"", "STATE_FILES", "iptables-save > ", "ip6tables-save > ", "mk_rollback iptables", "mk_rollback ip6tables",
                     "iptables-restore --test --noflush \"${b}/rollback.v4\"", "ip6tables-restore --test --noflush \"${b}/rollback.v6\"",
                     "state-before.txt", "SHA256SUMS", "install -d -m 0700",
                 })
            Assert.Contains(token, prepare, StringComparison.Ordinal);
        // The rollback is an explicit flush + reload of the LIVE chain in one transaction.
        Assert.Contains("echo ':DOCKER-USER - [0:0]'; echo '-F DOCKER-USER'; \"$1\"-save -t filter | grep '^-A DOCKER-USER '; echo COMMIT", raw, StringComparison.Ordinal);
        // The only paths prepare creates are under the new backup directory.
        Assert.DoesNotContain("> /etc", prepare, StringComparison.Ordinal);
        Assert.DoesNotContain(">> /etc", prepare, StringComparison.Ordinal);
    }

    [Fact]
    public void Verification_covers_rule_order_files_networks_docker_not_restarted_caddy_postgres_and_the_kernel_pieces()
    {
        var raw = Raw();
        var verify = raw[raw.IndexOf("verify_all() {", StringComparison.Ordinal)..raw.IndexOf("use_log()", StringComparison.Ordinal)];

        foreach (var token in new[]
                 {
                     "IPv4 DOCKER-USER equals the reviewed file", "IPv6 DOCKER-USER equals the reviewed file", "carry the reviewed hashes",
                     "physdev rules in the kernel", "v4_outside", "v6_outside", "docker_active_enter", "docker_nrestarts",
                     "container_${CADDY}", "container_${POSTGRES}", "networks", "unit_awid-docker-firewall.service", "unit_awid-firewall.conf",
                     "postgres_health", "probe_caddy_to_postgres", "probe_dns", "probe_egress_tcp", "xt_physdev", "br_netfilter", "bridge-nf-call-iptables",
                 })
            Assert.Contains(token, verify, StringComparison.Ordinal);
    }

    [Fact]
    public void Script_never_touches_docker0_the_daemon_configuration_or_the_tunnel_vm()
    {
        var code = Code();
        var raw = Raw();

        Assert.DoesNotContain("docker0", code, StringComparison.Ordinal);
        // The installer never hard-codes a host address (so it cannot touch either VM by address): the only IPv4 literals it may carry are private or loopback
        // ranges and the public DNS resolver its probes use. A hard-coded VM address would be a public address and fail here.
        foreach (Match literal in Regex.Matches(raw, @"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b"))
        {
            var octets = literal.Value.Split('.').Select(int.Parse).ToArray();
            var allowed = literal.Value == "1.1.1.1" || octets[0] is 10 or 127 || (octets[0] == 172 && octets[1] is >= 16 and <= 31) || (octets[0] == 192 && octets[1] == 168) || (octets[0] == 169 && octets[1] == 254);
            Assert.True(allowed, $"the installer hard-codes the public address {literal.Value}");
        }
        // daemon.json is only COPIED into the backup, never written.
        Assert.Matches(@"cp -a /etc/docker/daemon\.json ""\$\{b\}/daemon\.json""", raw);
        Assert.DoesNotMatch(@">\s*/etc/docker", code);
        Assert.DoesNotMatch(@"\bdaemon\.json\b[^\n]*(?:>|install|mv)", Regex.Replace(raw, @"cp -a /etc/docker/daemon\.json[^\n]*", ""));
    }

    [BashFact]
    public void Script_has_valid_bash_syntax()
    {
        var psi = new ProcessStartInfo(BashFactAttribute.BashPath!, "-n -s") { RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false };
        using var process = Process.Start(psi)!;
        process.StandardInput.Write(Raw());
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.True(process.ExitCode == 0, $"bash -n failed: {error}");
    }

    [BashFact]
    public void Script_refuses_to_run_on_the_wrong_host_with_exit_2_before_looking_at_anything_else()
    {
        var psi = new ProcessStartInfo(BashFactAttribute.BashPath!, "-s -- prepare --v4-sha256 x --v6-sha256 y")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["AWID_EXPECT_HOST"] = "no-such-host-" + Guid.NewGuid().ToString("N");
        using var process = Process.Start(psi)!;
        process.StandardInput.Write(Raw());
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.Equal(2, process.ExitCode);
        Assert.Contains("refusing to run", error, StringComparison.Ordinal);
    }

    [BashFact]
    public void Script_without_a_valid_mode_prints_usage_and_exits_2()
    {
        // 'usage' reads the script's own file, so run it from its path (forward slashes also work for Git Bash on Windows).
        var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Caller())!, "..", "..", ScriptPath)).Replace('\\', '/');
        var psi = new ProcessStartInfo(BashFactAttribute.BashPath!, $"\"{path}\" bogus") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var process = Process.Start(psi)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.Equal(2, process.ExitCode);
        Assert.Contains("prepare", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Script_uses_lf_line_endings_and_a_bash_shebang()
    {
        var bytes = File.ReadAllBytes(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Caller())!, "..", "..", ScriptPath)));

        Assert.DoesNotContain((byte)'\r', bytes);
        Assert.StartsWith("#!/usr/bin/env bash\n", System.Text.Encoding.UTF8.GetString(bytes, 0, 25));
    }

    private static string Caller([CallerFilePath] string file = "") => file;
}
