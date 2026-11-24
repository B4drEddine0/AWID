using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Awid.Tests.Deploy;

/// <summary>Runs only when real ufw rule files are provided (AWID_TEST_UFW_DIR, e.g. a directory of the Ubuntu package's /etc/ufw).</summary>
public sealed class UfwRealFilesFactAttribute : FactAttribute
{
    public static string? Dir => Environment.GetEnvironmentVariable("AWID_TEST_UFW_DIR") is { Length: > 0 } d && File.Exists(Path.Combine(d, "before.rules")) && File.Exists(Path.Combine(d, "before6.rules")) ? d : null;

    public UfwRealFilesFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || BashFactAttribute.BashPath is null || Dir is null) Skip = "set AWID_TEST_UFW_DIR to a directory with the real /etc/ufw before.rules and before6.rules (the isolated test container installs the ufw package for this).";
    }
}

/// <summary>
/// M6: deploy-vm/m1-host-input-compose.sh puts the AWID block into ufw's before.rules / before6.rules idempotently, in a private mktemp -d
/// directory, and verifies the exact rule counts and position before offering the result. These tests RUN the script under bash against
/// synthetic ufw files shaped like the stock ones, and (when provided) against the real Ubuntu ufw files: install once, install twice,
/// install over a file that already holds one or two blocks, and every refusal.
/// </summary>
public sealed class HostInputComposeScriptTests
{
    private const string Script = "deploy-vm/m1-host-input-compose.sh";
    private const string Start = "# >>> AWID host-input >>>";
    private const string End = "# <<< AWID host-input <<<";

    private static string RepoFile(string relative, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative));

    // The shape of Ubuntu's before.rules / before6.rules (header, required lines, loopback, conntrack, ICMP, user chain jump).
    private static string Ufw(string chain, string extra = "") => $"""
        #
        # rules.before
        #
        # Rules that should be run before the ufw command line added rules.
        # ufw-before-input etc. are filled in by ufw itself.
        #
        # Don't delete these required lines, otherwise there will be errors
        *filter
        :{chain} - [0:0]
        :{chain.Replace("input", "output")} - [0:0]
        :{chain.Replace("input", "forward")} - [0:0]
        # End required lines

        # allow all on loopback
        -A {chain} -i lo -j ACCEPT
        -A {chain.Replace("input", "output")} -o lo -j ACCEPT

        # quickly process packets for which we already have a connection
        -A {chain} -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT
        -A {chain} -m conntrack --ctstate INVALID -j DROP

        # ok icmp codes for INPUT
        -A {chain} -p icmp --icmp-type destination-unreachable -j ACCEPT

        # allow dhcp client to work
        -A {chain} -p udp --sport 67 --dport 68 -j ACCEPT
        {extra}
        # don't delete the 'COMMIT' line or these rules won't be processed
        COMMIT

        """.Replace("\r\n", "\n");

    /// <summary>The IPv4 deploy-api block (deploy-vm/ufw/before.rules.deploy-api.awid): composed right after the host-input block whenever that snippet is in the snippet directory.</summary>
    private static string DeployApiBlock() =>
        Regex.Match(File.ReadAllText(RepoFile("deploy-vm/ufw/before.rules.deploy-api.awid")).Replace("\r\n", "\n"), @"# >>> AWID deploy-api-input >>>\n.*?# <<< AWID deploy-api-input <<<\n", RegexOptions.Singleline).Value;

    private static string Block(string chain) =>
        $"{Start}\n-A {chain} -i deploy+ -m conntrack --ctstate RELATED,ESTABLISHED --ctdir REPLY -j ACCEPT\n-A {chain} -i deploy+ -j DROP\n{End}\n";

    private sealed class Workspace : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("awid-compose-").FullName;
        public string Ufw => Path.Combine(Root, "ufw");
        public string Snippets { get; set; }

        public Workspace(string? before = null, string? before6 = null)
        {
            Directory.CreateDirectory(Ufw);
            File.WriteAllText(Path.Combine(Ufw, "before.rules"), before ?? HostInputComposeScriptTests.Ufw("ufw-before-input"));
            File.WriteAllText(Path.Combine(Ufw, "before6.rules"), before6 ?? HostInputComposeScriptTests.Ufw("ufw6-before-input"));
            Snippets = RepoFile("deploy-vm/ufw");
        }

        public (int Exit, string Output, string? Out) Compose(string? outDir = null, string? ufwDir = null, bool test = false, params string[] extra)
        {
            var args = new List<string> { RepoFile(Script), "--ufw-dir", ufwDir ?? Ufw, "--snippet-dir", Snippets };
            if (outDir is not null) { args.Add("--out"); args.Add(outDir); }
            if (test) args.Add("--test");
            args.AddRange(extra);
            var psi = new ProcessStartInfo(BashFactAttribute.BashPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.Environment["TMPDIR"] = Root;                       // the default mktemp -d lands here, inside the workspace
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var process = Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            var match = Regex.Match(output, @"RESULT: OK out=(\S+)");
            return (process.ExitCode, output, match.Success ? match.Groups[1].Value : null);
        }

        public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } }
    }

    private static string Read(string dir, string file) => File.ReadAllText(Path.Combine(dir, file));
    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static int Count(string text, string needle) => Regex.Matches(text, Regex.Escape(needle)).Count;

    private static void AssertExactlyOneBlock(string composed, string chain)
    {
        Assert.Equal(1, Count(composed, Start));
        Assert.Equal(1, Count(composed, End));
        Assert.Equal(2, Regex.Matches(composed, $@"^-A {Regex.Escape(chain)} .*-i deploy\+", RegexOptions.Multiline).Count);
        // the two rules are the FIRST two rules of the chain, right after the anchor
        var firstRules = Regex.Matches(composed, $@"^-A {Regex.Escape(chain)} .*$", RegexOptions.Multiline).Take(2).Select(m => m.Value).ToList();
        Assert.All(firstRules, r => Assert.Contains("-i deploy+", r));
        Assert.True(composed.IndexOf("# End required lines", StringComparison.Ordinal) < composed.IndexOf(Start, StringComparison.Ordinal));
        Assert.True(composed.IndexOf(End, StringComparison.Ordinal) < composed.IndexOf("# allow all on loopback", StringComparison.Ordinal));
    }

    // ---- one install --------------------------------------------------------------------------------------------------------------------

    [LinuxBashFact]
    public void Composing_inserts_exactly_one_block_per_family_right_after_the_anchor_and_changes_nothing_else()
    {
        using var w = new Workspace();
        var (exit, output, outDir) = w.Compose();

        Assert.True(exit == 0, output);
        var v4 = Read(outDir!, "before.rules");
        var v6 = Read(outDir!, "before6.rules");
        AssertExactlyOneBlock(v4, "ufw-before-input");
        AssertExactlyOneBlock(v6, "ufw6-before-input");
        Assert.Equal(Ufw("ufw-before-input"), v4.Replace(Block("ufw-before-input"), "").Replace(DeployApiBlock(), ""));      // removing the block gives back the original, byte for byte
        Assert.Equal(Ufw("ufw6-before-input"), v6.Replace(Block("ufw6-before-input"), ""));
        Assert.Contains("RESULT: OK", output);
    }

    [LinuxBashFact]
    public void The_input_directory_is_never_modified()
    {
        using var w = new Workspace();
        var before = (Sha(Read(w.Ufw, "before.rules")), Sha(Read(w.Ufw, "before6.rules")), Directory.GetFiles(w.Ufw).Length);

        Assert.Equal(0, w.Compose().Exit);

        Assert.Equal(before, (Sha(Read(w.Ufw, "before.rules")), Sha(Read(w.Ufw, "before6.rules")), Directory.GetFiles(w.Ufw).Length));
    }

    [LinuxBashFact]
    public void The_default_output_is_a_fresh_private_mktemp_directory_with_private_files_and_no_leftovers()
    {
        using var w = new Workspace();
        var (_, _, outDir) = w.Compose();

        Assert.StartsWith(Path.Combine(w.Root, "awid-ufw."), outDir);                          // mktemp -d: unpredictable suffix
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(outDir!));   // 0700
        foreach (var file in Directory.GetFiles(outDir!))
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));                              // 0600
        Assert.Equal(["before.rules", "before6.rules"], Directory.GetFiles(outDir!).Select(Path.GetFileName).OrderBy(n => n).ToList());   // no temp files left
        Assert.NotEqual(w.Compose().Out, outDir);                                              // a second call gets another directory
    }

    // ---- install twice ------------------------------------------------------------------------------------------------------------------

    [LinuxBashFact]
    public void Installing_twice_is_byte_identical_and_never_adds_a_rule()
    {
        using var w = new Workspace();
        var first = w.Compose().Out!;

        // "Install" = the composed files become the live ufw files; then the procedure is run again.
        using var installed = new Workspace(Read(first, "before.rules"), Read(first, "before6.rules"));
        var second = installed.Compose().Out!;
        using var again = new Workspace(Read(second, "before.rules"), Read(second, "before6.rules"));
        var third = again.Compose().Out!;

        Assert.Equal(Read(first, "before.rules"), Read(second, "before.rules"));
        Assert.Equal(Read(first, "before6.rules"), Read(second, "before6.rules"));
        Assert.Equal(Read(first, "before.rules"), Read(third, "before.rules"));
        AssertExactlyOneBlock(Read(third, "before.rules"), "ufw-before-input");
        AssertExactlyOneBlock(Read(third, "before6.rules"), "ufw6-before-input");
    }

    [LinuxBashFact]
    public void A_file_that_already_holds_the_block_twice_from_the_old_procedure_comes_out_with_one()
    {
        var doubled = Ufw("ufw-before-input").Replace("# End required lines\n", "# End required lines\n" + Block("ufw-before-input") + Block("ufw-before-input"));
        using var w = new Workspace(doubled);
        Assert.Equal(2, Count(doubled, Start));

        var (exit, output, outDir) = w.Compose();

        Assert.True(exit == 0, output);
        AssertExactlyOneBlock(Read(outDir!, "before.rules"), "ufw-before-input");
        Assert.Equal(Ufw("ufw-before-input"), Read(outDir!, "before.rules").Replace(Block("ufw-before-input"), "").Replace(DeployApiBlock(), ""));
    }

    [LinuxBashFact]
    public void An_older_version_of_the_block_is_replaced_by_the_current_one()
    {
        var old = Ufw("ufw-before-input").Replace("# End required lines\n",
            $"# End required lines\n{Start}\n-A ufw-before-input -i deploy+ -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT\n-A ufw-before-input -i deploy+ -j DROP\n{End}\n");
        using var w = new Workspace(old);

        var (_, _, outDir) = w.Compose();

        var composed = Read(outDir!, "before.rules");
        Assert.Contains("--ctdir REPLY", composed);                 // the refreshed reply-only rule
        AssertExactlyOneBlock(composed, "ufw-before-input");
    }

    [LinuxBashFact]
    public void The_block_survives_other_edits_to_the_file_and_stays_unique()
    {
        var edited = Ufw("ufw-before-input", extra: "-A ufw-before-input -p tcp --dport 8443 -j ACCEPT");
        using var w = new Workspace(edited);
        var first = w.Compose().Out!;
        using var again = new Workspace(Read(first, "before.rules").Replace("COMMIT", "-A ufw-before-input -p tcp --dport 9999 -j ACCEPT\nCOMMIT"));

        var composed = Read(again.Compose().Out!, "before.rules");

        AssertExactlyOneBlock(composed, "ufw-before-input");
        Assert.Contains("--dport 9999", composed);                  // an edit made after the first install is kept
        Assert.Contains("--dport 8443", composed);
    }

    // ---- refusals: nothing is written, the exit code says so ------------------------------------------------------------------------------

    private static void AssertRefused(Workspace w, (int Exit, string Output, string? Out) result, string reason)
    {
        Assert.Equal(1, result.Exit);
        Assert.Contains("RESULT: REFUSED", result.Output);
        Assert.Contains(reason, result.Output);
        Assert.Null(result.Out);
        Assert.Empty(Directory.GetFiles(w.Root, "*.rules", SearchOption.AllDirectories).Where(p => !p.StartsWith(w.Ufw, StringComparison.Ordinal)));   // no result file anywhere
    }

    [LinuxBashFact]
    public void Unbalanced_markers_are_refused()
    {
        using var w = new Workspace(Ufw("ufw-before-input").Replace("# End required lines\n", $"# End required lines\n{Start}\n-A ufw-before-input -i deploy+ -j DROP\n"));
        AssertRefused(w, w.Compose(), "unbalanced AWID markers");
    }

    [LinuxBashFact]
    public void A_file_without_the_anchor_or_with_two_anchors_is_refused()
    {
        using var none = new Workspace(Ufw("ufw-before-input").Replace("# End required lines\n", ""));
        AssertRefused(none, none.Compose(), "expected exactly one '# End required lines'");

        using var two = new Workspace(Ufw("ufw-before-input").Replace("COMMIT", "# End required lines\nCOMMIT"));
        AssertRefused(two, two.Compose(), "expected exactly one '# End required lines'");
    }

    [LinuxBashFact]
    public void A_tenant_bridge_rule_that_someone_else_added_is_refused_because_the_count_would_be_wrong()
    {
        using var w = new Workspace(Ufw("ufw-before-input", extra: "-A ufw-before-input -i deploy+ -p tcp --dport 22 -j ACCEPT"));
        AssertRefused(w, w.Compose(), "exists outside the AWID block");
    }

    [LinuxBashFact]
    public void A_snippet_that_is_not_exactly_one_block_of_two_rules_is_refused()
    {
        using var w = new Workspace();
        var snippets = Path.Combine(w.Root, "snips");
        Directory.CreateDirectory(snippets);
        File.WriteAllText(Path.Combine(snippets, "before.rules.awid"), $"{Start}\n-A ufw-before-input -i deploy+ -j DROP\n{End}\n");   // one rule only
        File.Copy(RepoFile("deploy-vm/ufw/before6.rules.awid"), Path.Combine(snippets, "before6.rules.awid"));
        w.Snippets = snippets;

        AssertRefused(w, w.Compose(), "exactly two rules");
    }

    [LinuxBashFact]
    public void An_output_directory_that_is_not_empty_or_is_under_etc_or_is_the_ufw_directory_is_refused()
    {
        using var w = new Workspace();
        var notEmpty = Path.Combine(w.Root, "occupied");
        Directory.CreateDirectory(notEmpty);
        File.WriteAllText(Path.Combine(notEmpty, "x"), "x");

        Assert.Contains("--out is not empty", w.Compose(notEmpty).Output);
        Assert.Contains("--out must not be under /etc", w.Compose("/etc/awid-compose-test").Output);
        Assert.Equal(1, w.Compose(w.Ufw).Exit);
        Assert.False(Directory.Exists("/etc/awid-compose-test"));
    }

    [LinuxBashFact]
    public void An_unreadable_input_is_refused()
    {
        using var w = new Workspace();
        File.Delete(Path.Combine(w.Ufw, "before6.rules"));
        AssertRefused(w, w.Compose(), "cannot read");
    }

    // ---- what the script is allowed to do ---------------------------------------------------------------------------------------------------

    [Fact]
    public void The_script_never_writes_under_etc_never_removes_recursively_and_changes_no_host_state()
    {
        var raw = File.ReadAllText(RepoFile(Script)).Replace("\r\n", "\n");
        var code = PreflightScriptTests.ExecutableText(raw);

        foreach (var pattern in new[] { @"\bsudo\b", @"\bsystemctl\b", @"(?<![-\w/])ufw\s+(?:reload|disable|enable|allow|deny|reset|delete|insert|default)\b", @"\bdocker\b", @"\brm\s+-[a-zA-Z]*r", @"\bsed\s+-i\b", @"\btee\b", @"\bchown\b", @"\bmodprobe\b", @"\bsysctl\b", @"\b(?:apt|apt-get|dpkg)\b", @"(?<![-\w])ip6?tables(?:-nft|-legacy)?\s+(?:-[AIDFXNPRZ]\b|--(?:append|insert|delete|flush))", @"(?m)^\s*ip6?tables-restore\b(?![^\n]*--test)" })   // a restore invoked as a command must be a parse test; "command -v" probes are not invocations
            Assert.False(Regex.IsMatch(code, pattern), $"forbidden: {pattern}");
        Assert.Contains("mktemp -d", raw);
        Assert.Contains("umask 077", raw);
        Assert.Contains("must not be under /etc", raw);
        Assert.Contains("--test --noflush", raw);                                       // the only restore invocations are parse tests
    }

    [Fact]
    public void The_script_has_valid_bash_syntax_and_is_lf()
    {
        var raw = File.ReadAllText(RepoFile(Script));
        Assert.DoesNotContain('\r', raw);
        if (BashFactAttribute.BashPath is null) return;
        var psi = new ProcessStartInfo(BashFactAttribute.BashPath, "-n") { RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false };
        using var process = Process.Start(psi)!;
        process.StandardInput.Write(raw);
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void The_runbook_uses_this_script_and_no_longer_inserts_the_block_with_a_bare_awk_into_tmp()
    {
        var runbook = File.ReadAllText(RepoFile("docs/deploy-vm-setup.md")).Replace("\r\n", "\n");
        var section = runbook[runbook.IndexOf("Host-input protection (M1)", StringComparison.Ordinal)..].Split("\n## ")[0];

        Assert.Contains("m1-host-input-compose.sh", section);
        Assert.DoesNotContain("/tmp/before", section);
        Assert.DoesNotContain("awk -v block", section);
        Assert.Contains("exactly 2", section);                                          // the post-install count check
    }

    // ---- the real Ubuntu ufw files ----------------------------------------------------------------------------------------------------------

    [UfwRealFilesFact]
    public void The_real_ufw_files_compose_install_twice_and_parse_with_iptables_restore()
    {
        var real = UfwRealFilesFactAttribute.Dir!;
        using var w = new Workspace();
        File.Copy(Path.Combine(real, "before.rules"), Path.Combine(w.Ufw, "before.rules"), overwrite: true);
        File.Copy(Path.Combine(real, "before6.rules"), Path.Combine(w.Ufw, "before6.rules"), overwrite: true);
        var original4 = Read(w.Ufw, "before.rules");

        var (exit, output, first) = w.Compose();
        Assert.True(exit == 0, output);
        AssertExactlyOneBlock(Read(first!, "before.rules"), "ufw-before-input");
        AssertExactlyOneBlock(Read(first!, "before6.rules"), "ufw6-before-input");
        Assert.Equal(original4, Read(first!, "before.rules").Replace(Block("ufw-before-input"), "").Replace(DeployApiBlock(), ""));

        using var installed = new Workspace(Read(first!, "before.rules"), Read(first!, "before6.rules"));
        var second = installed.Compose().Out!;
        Assert.Equal(Read(first!, "before.rules"), Read(second, "before.rules"));
        Assert.Equal(Read(first!, "before6.rules"), Read(second, "before6.rules"));
        // the first two rules of ufw's input chain are the tenant protection, the next two are the Deploy API listener rules (IPv4 only); ufw's own loopback rule follows
        var rules = Regex.Matches(Read(first!, "before.rules"), @"^-A ufw-before-input .*$", RegexOptions.Multiline).Select(m => m.Value).ToList();
        Assert.Contains("-i deploy+", rules[0]);
        Assert.Contains("-i deploy+", rules[1]);
        Assert.Contains("-i awid-infra", rules[2]);
        Assert.Contains("-i awid-infra", rules[3]);
        Assert.Contains("-i lo", rules[4]);
    }
}
