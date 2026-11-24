using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Awid.Tests.Deploy;

/// <summary>
/// deploy-vm/m0-preflight-readonly.sh is run on the live Deploy VM before the firewall is installed, with root. Its one
/// promise is that it changes nothing. These tests enforce that by scanning the script's executable text (comments and quoted
/// text are removed; command substitutions inside double quotes are kept, because they run) and by allow-listing every
/// privileged or Docker/systemd call. They are static: they do not show what the script prints on a real host.
/// </summary>
public sealed class PreflightScriptTests
{
    private const string ScriptPath = "deploy-vm/m0-preflight-readonly.sh";

    private static string ReadScript([CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", ScriptPath))).Replace("\r\n", "\n");

    /// <summary>How long a child whose stdin pipe broke gets to finish exiting before the broken pipe is treated as a real error.</summary>
    private const int ExitGraceMilliseconds = 10_000;

    /// <summary>
    /// Streams a script to a child shell's stdin and closes it, for the tests whose script is EXPECTED to refuse and exit (code 2) at its host guard, long before the
    /// end of the script. The child can then be gone while the rest is still being written; a write to a pipe whose reader has exited is an IOException ("The pipe
    /// has been ended" on Windows, "Broken pipe" on Linux once the script exceeds the 64 KiB pipe buffer). That is swallowed ONLY when the child really has exited,
    /// which the caller then proves by asserting its exit code and output; with a live child the exception is a genuine failure and is rethrown unchanged.
    /// </summary>
    internal static void WriteScriptAndClose(Process process, string script)
    {
        try
        {
            process.StandardInput.Write(script);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            if (!process.WaitForExit(ExitGraceMilliseconds)) throw;
            try { process.StandardInput.Close(); } catch (IOException) { /* already broken: the child is gone */ }
        }
    }

    // ---- reduce the script to what the shell would execute -------------------------------------------------------------

    internal static string ExecutableText(string script)
    {
        var sb = new StringBuilder();
        var i = 0;
        Code(script, ref i, sb, stopAtParen: false);
        return sb.ToString();
    }

    private static void Code(string s, ref int i, StringBuilder sb, bool stopAtParen)
    {
        var depth = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '#' && (i == 0 || char.IsWhiteSpace(s[i - 1])))
            {
                while (i < s.Length && s[i] != '\n') i++;
                continue;
            }
            if (c == '\\') { i += 2; continue; }
            if (c == '\'')
            {
                i++;
                while (i < s.Length && s[i] != '\'') i++;
                i++;
                sb.Append(" '' ");
                continue;
            }
            if (c == '"') { i++; DoubleQuoted(s, ref i, sb); sb.Append(" \"\" "); continue; }
            if (c == '(') depth++;
            if (c == ')')
            {
                if (stopAtParen && depth == 0) { i++; return; }
                depth--;
            }
            sb.Append(c);
            i++;
        }
    }

    private static void DoubleQuoted(string s, ref int i, StringBuilder sb)
    {
        while (i < s.Length && s[i] != '"')
        {
            if (s[i] == '\\') { i += 2; continue; }
            if (s[i] == '$' && i + 1 < s.Length && s[i + 1] == '(')
            {
                i += 2;
                sb.Append(" $( ");
                Code(s, ref i, sb, stopAtParen: true);
                sb.Append(" ) ");
                continue;
            }
            i++;
        }
        i++;
    }

    private static string Code() => ExecutableText(ReadScript());

    [Fact]
    public void The_reducer_keeps_command_substitutions_inside_double_quotes_and_drops_plain_text()
    {
        var code = ExecutableText("""say "text with docker rm and > redirect" # docker kill""" + "\n" + """say "$(rm -rf /x)" 'systemctl stop y'""");

        Assert.DoesNotContain("docker rm", code);
        Assert.DoesNotContain("docker kill", code);
        Assert.DoesNotContain("systemctl stop", code);
        Assert.DoesNotContain(">", code);
        Assert.Contains("rm -rf", code);   // would run
    }

    // ---- nothing that changes state -----------------------------------------------------------------------------------

    [Fact]
    public void Script_contains_no_command_that_changes_state()
    {
        var code = Code();
        (string Name, string Pattern)[] forbidden =
        [
            ("systemctl mutation", @"\bsystemctl\s+(?:restart|start|stop|reload|reload-or-restart|try-restart|enable|disable|mask|unmask|daemon-reload|daemon-reexec|kill|reset-failed|set-property|edit|isolate|reboot|poweroff|halt|link|preset)\b"),
            ("docker mutation", @"\bdocker\s+(?:rm|rmi|stop|kill|restart|start|run|exec|create|build|pull|push|commit|cp|prune|update|rename|pause|unpause|load|save|import|login|logout|compose|system\s+prune|(?:network|volume|image|container)\s+(?:rm|create|connect|disconnect|prune|remove))\b"),
            ("dk mutation", @"\bdk\s+(?:rm|rmi|stop|kill|restart|start|run|exec|create|build|pull|push|commit|cp|prune|update|rename|pause|unpause|load|save|import|login|logout|compose|(?:network|volume|image|container)\s+(?:rm|create|connect|disconnect|prune|remove))\b"),
            ("module load/unload", @"\b(?:rmmod|insmod|depmod)\b|\bmodprobe\s+(?!-n\b)"),
            ("conntrack change", @"\bconntrack\s+-[DFIUEC]\b|\bconntrack\s+--(?:delete|flush|create|update|event)\b"),
            ("sysctl write", @"\bsysctl\s+(?:-w\b|--write\b)|\bsysctl\s+\S+="),
            ("iptables change", @"\bip6?tables(?:-nft|-legacy)?\s+(?:-[AIDFXNPRZ]\b|--(?:append|insert|delete|flush|new-chain|delete-chain|policy|rename-chain|replace|zero)\b)"),
            ("nft change", @"\bnft\s+(?:add|delete|flush|insert|create|replace|rename|destroy|-f)\b"),
            ("ip change", @"\bip\s+(?:-\S+\s+)*(?:link\s+(?:add|del|set)|addr(?:ess)?\s+(?:add|del|flush)|route\s+(?:add|del|replace|flush)|netns\s+(?:add|del))\b"),
            ("package manager", @"\b(?:apt|apt-get|aptitude|dpkg\s+-i|dpkg\s+--install|snap|pip3?|npm|yum|dnf|rpm)\b"),
            ("power", @"\b(?:reboot|shutdown|poweroff|halt|init\s+[0-6])\b"),
            ("file change", @"\b(?:rm|mv|cp|chmod|chown|chgrp|mkdir|rmdir|touch|truncate|ln|install|dd|mkfs|mount|umount|tee|sed\s+-i|patch)\s"),
            ("process control", @"\b(?:kill|killall|pkill)\s"),
            ("user/group", @"\b(?:useradd|usermod|userdel|groupadd|passwd|visudo)\b"),
            ("network fetch", @"\b(?:curl|wget|nc|ncat|ssh|scp|rsync)\s"),
            ("eval", @"\beval\b|\bsource\s|(?:^|\s)\.\s+\S"),
        ];

        foreach (var (name, pattern) in forbidden)
            Assert.False(Regex.IsMatch(code, pattern, RegexOptions.Multiline), $"forbidden ({name}) found; pattern {pattern}: {Regex.Match(code, pattern, RegexOptions.Multiline).Value.Trim()}");
    }

    [Fact]
    public void Script_never_redirects_output_into_a_file()
    {
        // After removing comments and quoted text, the only '>' that may remain is a redirect to /dev/null, a dup of a standard
        // stream (2>&1) or a comparison inside the unquoted awk-free text (>=). Nothing may be written to a path.
        var code = Code();
        var allowed = Regex.Replace(code, @"\d?>&\d|\d?>\s*/dev/null|>=", " ");

        Assert.DoesNotContain(">", allowed);
    }

    [Fact]
    public void Every_restore_runs_with_test_and_nothing_else_may_restore_rules()
    {
        var code = Code();

        // The single restore invocation passes through "priv <tool> --test --noflush <file>".
        var restores = Regex.Matches(code, @"[^\n]*--noflush[^\n]*").Select(m => m.Value).ToList();
        Assert.NotEmpty(restores);
        Assert.All(restores, line => Assert.Contains("--test", line, StringComparison.Ordinal));
        // The restore tools only ever appear as arguments of restore_test (IPv4 and IPv6), never as commands of their own.
        Assert.Equal(2, Regex.Matches(code, @"\brestore_test\s+\d+").Count);
        Assert.DoesNotMatch(@"(?m)^\s*(?:priv\s+)?ip6?tables-restore\b", code);
        Assert.DoesNotMatch(@"\biptables-apply\b|\bnetfilter-persistent\s+(?:save|reload|start|stop|restart|flush|reset)\b|\bufw\s+(?:enable|disable|allow|deny|reload|reset|delete)\b", code);
    }

    [Fact]
    public void Privileged_and_docker_and_systemd_calls_are_restricted_to_read_only_forms()
    {
        var code = Code();
        // Drop the three helper definitions ("priv() { ... }", "dk() { ... }") - they forward "$@" by design.
        var body = Regex.Replace(code, @"^(?:priv|dk)\(\)[^\n]*$", "", RegexOptions.Multiline);

        // Every use of priv: iptables/ip6tables -S|-L|-t raw -S, conntrack -L, cat, test -r, nft list, docker info/version, or the --test restore.
        foreach (Match m in Regex.Matches(body, @"\bpriv\b[^\n]*"))
        {
            var line = m.Value;
            var ok = Regex.IsMatch(line, @"^priv\s+ip6?tables\s+(?:-S|-L|-t\s+raw\s+-S|--version)\b")
                  || Regex.IsMatch(line, @"^priv\s+conntrack\s+-L\b")
                  || Regex.IsMatch(line, @"^priv\s+cat\s+/proc/")
                  || Regex.IsMatch(line, @"^priv\s+test\s+-r\s+/proc/")
                  || Regex.IsMatch(line, @"^priv\s+nft\s+list\b")
                  || Regex.IsMatch(line, @"^priv\s+docker\s+(?:info|version)\b")
                  || Regex.IsMatch(line, @"^priv\s+\S*\s*--test\s+--noflush\b")
                  || Regex.IsMatch(line, @"^priv\s*$");
            Assert.True(ok, $"priv used with a form that is not on the read-only allow-list: {line}");
        }

        foreach (Match m in Regex.Matches(body, @"\bdk\s+(\S+)(?:\s+(\S+))?"))
        {
            var verb = m.Groups[1].Value;
            var sub = m.Groups[2].Value;
            var ok = verb is "info" or "version" or "ps" or "inspect" || (verb == "network" && sub is "ls" or "inspect");
            Assert.True(ok, $"dk used with a non-read-only verb: {m.Value}");
        }

        foreach (Match m in Regex.Matches(body, @"\bsystemctl\s+(\S+)"))
            Assert.Contains(m.Groups[1].Value, new[] { "show", "cat", "is-enabled", "is-active", "list-units", "list-jobs", "list-dependencies", "status" });

        foreach (Match m in Regex.Matches(body, @"\bmodprobe\s+(\S+)"))
            Assert.Equal("-n", m.Groups[1].Value);

        foreach (Match m in Regex.Matches(body, @"(?<!-v )\bsudo\b[^\n]*"))
            Assert.True(Regex.IsMatch(m.Value, @"^sudo\s+-n\b"), $"sudo must always be 'sudo -n': {m.Value}");
    }

    [Fact]
    public void Script_does_not_read_environment_variables_secrets_or_container_environments()
    {
        var code = Code();

        Assert.DoesNotMatch(@"\b(?:env|printenv|set)\s*\|", code);
        Assert.DoesNotMatch(@"\bdocker\s+(?:inspect|logs|exec)\b(?!\s+-f)", code.Replace("\"\"", ""));
        // docker inspect is only ever called with an explicit -f format; the formats must not name the environment.
        var script = ReadScript();
        foreach (Match m in Regex.Matches(script, @"inspect\s+-f\s+'([^']*)'"))
        {
            Assert.DoesNotContain(".Config.Env", m.Groups[1].Value, StringComparison.Ordinal);
            Assert.DoesNotContain(".Env", m.Groups[1].Value, StringComparison.Ordinal);
            Assert.DoesNotContain(".Args", m.Groups[1].Value, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("/proc/*/environ", script, StringComparison.Ordinal);
        Assert.DoesNotContain("--format '{{json", script, StringComparison.Ordinal);
    }

    // ---- the guard, structure and coverage -------------------------------------------------------------------------------

    [Fact]
    public void Script_refuses_to_run_on_any_host_but_the_deploy_vm()
    {
        var script = ReadScript();
        var guard = script.IndexOf("if [ \"${HOST}\" != \"${EXPECT_HOST}\" ]", StringComparison.Ordinal);
        var firstProbe = script.IndexOf("priv()", StringComparison.Ordinal);
        var firstSudo = script.IndexOf("sudo -n true", StringComparison.Ordinal);

        Assert.Contains("EXPECT_HOST=\"${AWID_EXPECT_HOST:-awid-deploy-vm}\"", script, StringComparison.Ordinal);
        Assert.True(guard > 0 && guard < firstProbe && guard < firstSudo, "the hostname guard must run before any privileged or Docker command");
        Assert.Matches(@"if \[ ""\$\{HOST\}"" != ""\$\{EXPECT_HOST\}"" \]; then\n\s+emit BLOCKED[^\n]*\n\s+exit 2", script);
    }

    [Fact]
    public void Script_covers_each_requested_check_and_reports_only_the_four_status_words()
    {
        var script = ReadScript();

        string[] required =
        [
            "iptables-restore", "ip6tables-restore", "--test", "xt_physdev", "br_netfilter", "bridge-nf-call-iptables",
            "DOCKER-FORWARD", "DOCKER-BRIDGE", "DOCKER-CT", "DOCKER-INTERNAL", "DOCKER-ISOLATION", "iptables --version",
            "network ls", "network inspect", "conntrack", "/proc/net/nf_conntrack", "iptables -L DOCKER-USER -nvx",
            "awid-docker-firewall-preload", "docker.service.d", "RestartPolicy", "ps --format",
        ];
        foreach (var token in required) Assert.Contains(token, script, StringComparison.Ordinal);

        var statuses = Regex.Matches(script, @"\bemit\s+(PASS|FAIL|BLOCKED|NOT\\ VERIFIED)\b").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.Equal(["BLOCKED", "FAIL", "NOT\\ VERIFIED", "PASS"], statuses.Order());
        // Checks 01/02 are the two restore_test calls; 03..10 each emit their own id. 10 checks in total, as requested.
        Assert.Contains("restore_test 01 IPv4", script, StringComparison.Ordinal);
        Assert.Contains("restore_test 02 IPv6", script, StringComparison.Ordinal);
        for (var n = 3; n <= 10; n++)
            Assert.Matches($@"emit \S+(?:\\ VERIFIED)? ""{n:00}""", script);
    }

    [BashFact]
    public void Script_has_valid_bash_syntax()
    {
        var psi = new ProcessStartInfo(BashFactAttribute.BashPath!, "-n -s")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(psi)!;
        process.StandardInput.Write(ReadScript());
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.True(process.ExitCode == 0, $"bash -n failed: {error}");
    }

    [BashFact]
    public void Script_exits_with_code_2_and_touches_nothing_when_the_hostname_does_not_match()
    {
        var psi = new ProcessStartInfo(BashFactAttribute.BashPath!, "-s")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["AWID_EXPECT_HOST"] = "this-host-name-does-not-exist-" + Guid.NewGuid().ToString("N");
        using var process = Process.Start(psi)!;
        WriteScriptAndClose(process, ReadScript());
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        Assert.Equal(2, process.ExitCode);
        Assert.Contains("[BLOCKED] 00", output, StringComparison.Ordinal);
        Assert.Contains("refusing to run", output, StringComparison.Ordinal);
        // Nothing past the guard ran: no check section was printed.
        Assert.DoesNotContain("== 00 environment ==", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Script_uses_lf_line_endings_and_a_bash_shebang()
    {
        var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Caller())!, "..", "..", ScriptPath));
        var bytes = File.ReadAllBytes(path);

        Assert.DoesNotContain((byte)'\r', bytes);
        Assert.StartsWith("#!/usr/bin/env bash\n", Encoding.UTF8.GetString(bytes, 0, 25));
    }

    private static string Caller([CallerFilePath] string file = "") => file;
}
