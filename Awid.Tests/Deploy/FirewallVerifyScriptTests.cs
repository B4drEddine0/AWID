using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Awid.Runtime;

namespace Awid.Tests.Deploy;

/// <summary>Runs only on Linux with a working bash (the CI job and the isolated Linux test container).</summary>
public sealed class LinuxBashFactAttribute : FactAttribute
{
    public LinuxBashFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || BashFactAttribute.BashPath is null) Skip = "needs Linux and bash; the Linux CI job runs this check.";
    }
}

/// <summary>
/// deploy-vm/awid-firewall-verify.sh: what it may do (static), and how it behaves (run for real under bash with stub
/// iptables-save / modinfo and fixture files, writing to a temporary directory). The behavioural tests prove the status
/// record is atomic, timestamped, hash-bound, invalidated first and on failure, and that every check can fail it - and that the
/// C# reader accepts exactly what the script writes. They do NOT prove what the real kernel's iptables-save prints on the
/// Deploy VM: the stubs print the format measured there. deploy-vm/tests/host-input-netns-test.sh runs the script against a
/// real iptables in an isolated Linux container, and the VM-side check is the first run of the unit after the M1 install.
/// </summary>
public sealed class FirewallVerifyScriptTests
{
    private const string Script = "deploy-vm/awid-firewall-verify.sh";

    private static string RepoFile(string relative, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative));

    private static string Raw() => File.ReadAllText(RepoFile(Script)).Replace("\r\n", "\n");
    private static string Code() => PreflightScriptTests.ExecutableText(Raw());

    // ---- static ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_script_changes_no_firewall_state_loads_no_module_and_restarts_nothing()
    {
        var code = Code();
        (string Name, string Pattern)[] forbidden =
        [
            ("restore", @"\bip6?tables-restore\b"),
            ("direct iptables change", @"(?<![-\w])ip6?tables(?:-nft|-legacy)?\s+(?:-[AIDFXNPRZ]\b|--(?:append|insert|delete|flush|new-chain|delete-chain|policy|rename-chain|replace|zero)\b)"),
            ("nft", @"\bnft\b"),
            ("ip", @"\bip\s+(?:link|addr|route|netns)\b"),
            ("systemctl", @"\bsystemctl\b"),
            ("docker", @"\bdocker\b"),
            ("module load", @"\b(?:modprobe|rmmod|insmod|depmod)\b"),
            ("sysctl", @"\bsysctl\b"),
            ("package manager", @"\b(?:apt|apt-get|dpkg|snap|pip3?|npm|yum|dnf|rpm)\b"),
            ("power", @"\b(?:reboot|shutdown|poweroff|halt)\b"),
            ("network", @"\b(?:ssh|scp|rsync|curl|wget|nc|ncat)\s"),
            ("eval", @"\beval\b|\bsource\s"),
            ("recursive removal", @"\brm\s+-[a-zA-Z]*r"),
        ];

        foreach (var (name, pattern) in forbidden)
            Assert.False(Regex.IsMatch(code, pattern, RegexOptions.Multiline), $"forbidden ({name}): {Regex.Match(code, pattern, RegexOptions.Multiline).Value.Trim()}");
    }

    [Fact]
    public void The_only_files_the_script_writes_are_its_own_temporary_file_and_the_status_it_renames_it_to()
    {
        var raw = Raw();
        var code = Code();

        Assert.Single(Regex.Matches(code, @"\bmktemp\b"));
        Assert.Contains("mktemp \"${STATUS_DIR}/.status.XXXXXX\"", raw);                          // same directory => the rename is atomic
        foreach (Match m in Regex.Matches(raw, @"^[^#\n]*\bmv\b[^\n]*$", RegexOptions.Multiline))
            Assert.Contains("mv -f \"${tmp}\" \"${STATUS_FILE}\"", m.Value);
        foreach (Match m in Regex.Matches(raw, @"^[^#\n]*\brm\b[^\n]*$", RegexOptions.Multiline))
            Assert.True(m.Value.Contains("rm -f \"${tmp}\"") || m.Value.Contains("rm -f -- \"${STATUS_FILE}\""), $"unexpected removal: {m.Value}");   // its own temp file, or the old verdict (invalidate_hard)
        Assert.Contains("chmod 0644 \"${tmp}\"", raw);
        // No redirection into any other file (checked on the raw lines, comments excluded; "2>&1" and ">&2" are not files).
        var rawCode = string.Join('\n', raw.Split('\n').Where(l => !l.TrimStart().StartsWith('#')));
        var redirects = Regex.Matches(rawCode, @"(?<![0-9&<>=-])>(?![&>])\s*(\S+)").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(redirects);
        Assert.All(redirects, target => Assert.Contains(target, new[] { "\"${tmp}\"", "/dev/null" }));
    }

    [Fact]
    public void The_previous_verdict_is_invalidated_before_any_check_runs()
    {
        var raw = Raw();
        var invalidate = raw.IndexOf("FAILURES=(\"verification in progress\")", StringComparison.Ordinal);
        var write = raw.IndexOf("write_status false", invalidate, StringComparison.Ordinal);
        var firstCheck = raw.IndexOf("check_family v4", StringComparison.Ordinal);

        Assert.True(invalidate > 0 && write > invalidate && firstCheck > write, "invalidate (write ok:false) must come before the first check");
        // Any exit that is not a completed run writes a failed record.
        Assert.Contains("trap on_exit EXIT", raw);
        Assert.Contains("verifier did not complete", raw);
        Assert.Contains("trap 'exit 143' TERM", raw);
    }

    [Fact]
    public void Every_failed_check_ends_in_a_failed_record_and_a_non_zero_exit()
    {
        var raw = Raw();
        Assert.Contains("write_status false || invalidate_hard", raw);       // a failed record that cannot be written removes the old verdict
        Assert.Contains("write_status true", raw);
        Assert.Equal(1, Regex.Matches(raw, @"write_status true").Count);   // ok:true is written in exactly one place: after zero failures
        Assert.Matches(@"if \[ ""\$\{#FAILURES\[@\]\}"" -eq 0 \]; then\s+write_status true", raw);
    }

    [Fact]
    public void The_script_has_valid_bash_syntax()
    {
        if (BashFactAttribute.BashPath is null) return;
        var psi = new ProcessStartInfo(BashFactAttribute.BashPath, "-n") { RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false };
        using var process = Process.Start(psi)!;
        process.StandardInput.Write(Raw());
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void Every_field_the_runtime_reads_is_written_by_the_script()
    {
        var raw = Raw();
        var keys = typeof(FirewallStatus).GetProperties().Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()!.Name).ToList();

        Assert.Equal(12, keys.Count);
        foreach (var key in keys) Assert.Contains($"\"{key}\"", raw);
        Assert.Contains("\"schema\": 1", raw);
        Assert.Equal(FirewallStatus.CurrentSchema, 1);
    }

    [Fact]
    public void The_host_input_rules_the_script_expects_are_exactly_the_snippets()
    {
        var raw = Raw();
        var want1 = Regex.Match(raw, @"want1=""(.+)""").Groups[1].Value;
        var want2 = Regex.Match(raw, @"want2=""(.+)""").Groups[1].Value;

        foreach (var (file, chain) in new[] { ("deploy-vm/ufw/before.rules.awid", "ufw-before-input"), ("deploy-vm/ufw/before6.rules.awid", "ufw6-before-input") })
        {
            var rules = File.ReadAllLines(RepoFile(file)).Where(l => l.StartsWith("-A ", StringComparison.Ordinal)).ToList();
            Assert.Equal([want1.Replace("${chain}", chain), want2.Replace("${chain}", chain)], rules);
        }
    }

    // ---- behaviour: the script run under bash against fixtures ----------------------------------------------------------------

    private static readonly string V4Rules = File.ReadAllText(RepoFile("deploy-vm/firewall/docker-user.v4.rules")).Replace("\r\n", "\n");
    private static readonly string V6Rules = File.ReadAllText(RepoFile("deploy-vm/firewall/docker-user.v6.rules")).Replace("\r\n", "\n");

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The DOCKER-USER rules of a file the way iptables-save prints them (measured on the Deploy VM).</summary>
    private static List<string> AsSaved(string rulesFile) => rulesFile.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("-A DOCKER-USER ", StringComparison.Ordinal))
        .Select(l => l.Replace("-p tcp --dport", "-p tcp -m tcp --dport").Replace("-p udp --dport", "-p udp -m udp --dport").Replace("ESTABLISHED,RELATED", "RELATED,ESTABLISHED")).ToList();

    public sealed class Fixture : IDisposable
    {
        public string Dir { get; } = Directory.CreateTempSubdirectory("awid-verify-").FullName;
        public string Status => Path.Combine(Dir, "run", "status.json");
        public List<string> V4Chain = AsSaved(V4Rules);
        public List<string> V6Chain = AsSaved(V6Rules);
        public List<string> V4ForwardJumps = ["-A FORWARD -j DOCKER-USER", "-A FORWARD -j DOCKER-FORWARD"];
        public List<string> V6ForwardJumps = ["-A FORWARD -j DOCKER-USER", "-A FORWARD -j DOCKER-FORWARD"];
        public List<string> V4Input = ["-A INPUT -j ufw-before-logging-input", "-A INPUT -j ufw-before-input"];
        public List<string> V6Input = ["-A INPUT -j ufw6-before-logging-input", "-A INPUT -j ufw6-before-input"];
        public List<string> V4Ufw = ["-A ufw-before-input -i deploy+ -m conntrack --ctstate RELATED,ESTABLISHED --ctdir REPLY -j ACCEPT", "-A ufw-before-input -i deploy+ -j DROP", "-A ufw-before-input -i lo -j ACCEPT", "-A ufw-before-input -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT"];
        public List<string> V6Ufw = ["-A ufw6-before-input -i deploy+ -m conntrack --ctstate RELATED,ESTABLISHED --ctdir REPLY -j ACCEPT", "-A ufw6-before-input -i deploy+ -j DROP", "-A ufw6-before-input -i lo -j ACCEPT"];
        public string ProcModules = "xt_physdev 12288 0 - Live 0x0000000000000000\nbr_netfilter 36864 0 - Live 0x0000000000000000\n";
        public bool ModinfoSucceeds = true;
        public bool V4SaveFails;
        public string? HangIn;     // "v4" => iptables-save sleeps
        public string BootId = "3c0d7a9e-0000-4000-8000-000000000001";
        public string V4RulesFile = V4Rules;
        public string V6RulesFile = V6Rules;
        public bool V4RulesFileExists = true;
        public int? MktempFailAt;                 // the Nth call to mktemp (and every later one) fails: a status directory that cannot be written
        public string UfwDefaults = "IPV6=yes\n";

        public Fixture() { Directory.CreateDirectory(Path.Combine(Dir, "etc")); Directory.CreateDirectory(Path.Combine(Dir, "bin")); }

        private static string Dump(IEnumerable<string> forward, IEnumerable<string> input, IEnumerable<string> ufw, IEnumerable<string> chain) =>
            "# Generated by iptables-save v1.8.10 (nf_tables)\n*filter\n:INPUT DROP [0:0]\n:FORWARD DROP [0:0]\n:OUTPUT ACCEPT [0:0]\n:DOCKER-USER - [0:0]\n" +
            string.Join('\n', input.Concat(forward).Concat(chain).Concat(ufw)) + "\nCOMMIT\n# Completed\n";

        public void Write()
        {
            File.WriteAllText(Path.Combine(Dir, "etc", "boot_id"), BootId + "\n");
            File.WriteAllText(Path.Combine(Dir, "etc", "modules"), ProcModules);
            Directory.CreateDirectory(Path.Combine(Dir, "rules"));
            if (V4RulesFileExists) File.WriteAllText(Path.Combine(Dir, "rules", "docker-user.v4.rules"), V4RulesFile);
            File.WriteAllText(Path.Combine(Dir, "rules", "docker-user.v6.rules"), V6RulesFile);
            File.WriteAllText(Path.Combine(Dir, "etc", "v4.save"), Dump(V4ForwardJumps, V4Input, V4Ufw, V4Chain));
            File.WriteAllText(Path.Combine(Dir, "etc", "v6.save"), Dump(V6ForwardJumps, V6Input, V6Ufw, V6Chain));
            Stub("iptables-save", V4SaveFails ? "exit 1" : HangIn == "v4" ? "sleep 30" : $"cat '{Path.Combine(Dir, "etc", "v4.save")}'");
            Stub("ip6tables-save", $"cat '{Path.Combine(Dir, "etc", "v6.save")}'");
            Stub("modinfo", ModinfoSucceeds ? "exit 0" : "exit 1");
            File.WriteAllText(Path.Combine(Dir, "etc", "ufw-default"), UfwDefaults);
            if (MktempFailAt is { } at)
            {
                // A mktemp that works for its first (at - 1) calls and then fails: the status directory stops being writable part way through.
                var counter = Path.Combine(Dir, "etc", "mktemp.count");
                File.Delete(counter);
                var real = File.Exists("/usr/bin/mktemp") ? "/usr/bin/mktemp" : "/bin/mktemp";
                Stub("mktemp", $"c=\"{counter}\"; n=$(cat \"$c\" 2>/dev/null || echo 0); n=$((n+1)); echo $n > \"$c\"; if [ \"$n\" -ge {at} ]; then echo \"mktemp: injected failure\" >&2; exit 1; fi; exec {real} \"$@\"");
            }
            else File.Delete(Path.Combine(Dir, "bin", "mktemp"));
        }

        private void Stub(string name, string body)
        {
            var path = Path.Combine(Dir, "bin", name);
            File.WriteAllText(path, $"#!/bin/sh\n{body}\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public (int ExitCode, string Output) Run(int? killAfterSeconds = null, string signal = "KILL")
        {
            Write();
            var args = killAfterSeconds is { } s ? $"-s {signal} {s} {BashFactAttribute.BashPath} {RepoFile(Script)}" : RepoFile(Script);
            var psi = new ProcessStartInfo(killAfterSeconds is null ? BashFactAttribute.BashPath! : "timeout", killAfterSeconds is null ? args : args)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            };
            psi.Environment["AWID_VERIFY_TESTING"] = "1";
            psi.Environment["AWID_FIREWALL_DIR"] = Path.Combine(Dir, "rules");
            psi.Environment["AWID_STATUS_FILE"] = Status;
            psi.Environment["AWID_BOOT_ID_FILE"] = Path.Combine(Dir, "etc", "boot_id");
            psi.Environment["AWID_PROC_MODULES"] = Path.Combine(Dir, "etc", "modules");
            psi.Environment["AWID_IPTABLES_SAVE"] = Path.Combine(Dir, "bin", "iptables-save");
            psi.Environment["AWID_IP6TABLES_SAVE"] = Path.Combine(Dir, "bin", "ip6tables-save");
            psi.Environment["AWID_MODINFO"] = Path.Combine(Dir, "bin", "modinfo");
            psi.Environment["AWID_UFW_DEFAULTS"] = Path.Combine(Dir, "etc", "ufw-default");
            if (MktempFailAt is not null) psi.Environment["PATH"] = Path.Combine(Dir, "bin") + Path.PathSeparator + psi.Environment["PATH"];
            using var process = Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output);
        }

        public JsonElement ReadStatus() => JsonDocument.Parse(File.ReadAllText(Status)).RootElement.Clone();
        public void Dispose() { try { Directory.Delete(Dir, true); } catch (IOException) { } }
    }

    private static FirewallStatusResult Evaluate(Fixture f, string? json = null) =>
        FirewallStatusEvaluator.Evaluate(json ?? File.ReadAllText(f.Status), DateTimeOffset.UtcNow, f.BootId, new FirewallExpectations(Sha(f.V4RulesFile), Sha(f.V6RulesFile), TimeSpan.FromSeconds(90)));

    [LinuxBashFact]
    public void A_healthy_host_produces_an_ok_status_the_runtime_accepts()
    {
        using var f = new Fixture();
        var (exit, output) = f.Run();

        Assert.True(exit == 0, output);
        var status = f.ReadStatus();
        Assert.True(status.GetProperty("ok").GetBoolean());
        Assert.Equal(Sha(V4Rules), status.GetProperty("v4FileSha256").GetString());       // bound to the installed files
        Assert.Equal(Sha(V6Rules), status.GetProperty("v6FileSha256").GetString());
        Assert.Matches("^[0-9a-f]{64}$", status.GetProperty("v4ChainSha256").GetString()!);
        Assert.Matches("^[0-9a-f]{64}$", status.GetProperty("v6ChainSha256").GetString()!);
        Assert.True(status.GetProperty("hostInput").GetBoolean());
        Assert.Equal("loaded", status.GetProperty("xtPhysdev").GetString());
        Assert.Equal("loaded", status.GetProperty("brNetfilter").GetString());
        Assert.Equal(f.BootId, status.GetProperty("bootId").GetString());
        Assert.Equal(0, status.GetProperty("failures").GetArrayLength());
        var stamp = DateTimeOffset.Parse(status.GetProperty("generatedAt").GetString()!);
        Assert.InRange((DateTimeOffset.UtcNow - stamp).TotalSeconds, -5, 30);              // timestamped now

        var result = Evaluate(f);                                                          // the C# reader accepts exactly this
        Assert.True(result.Ok, result.Reason);
    }

    [LinuxBashFact]
    public void The_status_file_is_world_readable_not_writable_and_nothing_else_is_left_behind()
    {
        using var f = new Fixture();
        f.Run();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead, File.GetUnixFileMode(f.Status));
        Assert.Equal(["status.json"], Directory.GetFileSystemEntries(Path.GetDirectoryName(f.Status)!).Select(Path.GetFileName).ToList());   // no temp file
    }

    public static TheoryData<string, Action<Fixture>> Failures => new()
    {
        { "v4 chain: a rule removed", f => f.V4Chain.RemoveAt(f.V4Chain.Count - 2) },
        { "v4 chain: two rules swapped", f => (f.V4Chain[3], f.V4Chain[4]) = (f.V4Chain[4], f.V4Chain[3]) },
        { "v4 chain: an extra rule", f => f.V4Chain.Insert(0, "-A DOCKER-USER -s 203.0.113.9/32 -j ACCEPT") },
        { "v4 chain: the isolation drops moved behind conntrack", f => { var r = f.V4Chain[0]; f.V4Chain.RemoveAt(0); f.V4Chain.Insert(3, r); } },
        { "v6 chain: a rule removed", f => f.V6Chain.RemoveAt(1) },
        { "v6 chain: empty", f => f.V6Chain.Clear() },
        { "FORWARD does not jump to DOCKER-USER first (v4)", f => f.V4ForwardJumps.Reverse() },
        { "FORWARD does not jump to DOCKER-USER first (v6)", f => f.V6ForwardJumps.Reverse() },
        { "v4 host-input missing", f => f.V4Ufw.RemoveRange(0, 2) },
        { "v6 host-input missing", f => f.V6Ufw.RemoveRange(0, 2) },
        { "v4 host-input not the first rules", f => { var r = f.V4Ufw[0]; f.V4Ufw.RemoveAt(0); f.V4Ufw.Insert(2, r); } },
        { "v4 host-input drop before the reply accept", f => (f.V4Ufw[0], f.V4Ufw[1]) = (f.V4Ufw[1], f.V4Ufw[0]) },
        { "v4 host-input without --ctdir REPLY", f => f.V4Ufw[0] = f.V4Ufw[0].Replace(" --ctdir REPLY", "") },
        { "v4 host-input on another interface pattern", f => f.V4Ufw[1] = f.V4Ufw[1].Replace("deploy+", "br+") },
        { "an accept in INPUT before ufw", f => f.V4Input.Insert(0, "-A INPUT -i deploy+ -j ACCEPT") },
        { "v4 host-input rules duplicated (a repeated install)", f => f.V4Ufw.InsertRange(2, [f.V4Ufw[0], f.V4Ufw[1]]) },
        { "v6 host-input rules duplicated (a repeated install)", f => f.V6Ufw.InsertRange(2, [f.V6Ufw[0], f.V6Ufw[1]]) },
        { "a stray third tenant-bridge rule", f => f.V4Ufw.Add("-A ufw-before-input -i deploy+ -p tcp -m tcp --dport 22 -j ACCEPT") },
        { "INPUT never jumps to ufw-before-input", f => f.V6Input.RemoveAt(1) },
        { "xt_physdev missing", f => { f.ProcModules = "br_netfilter 36864 0 - Live 0x0\n"; f.ModinfoSucceeds = false; } },
        { "iptables-save fails", f => f.V4SaveFails = true },
        { "ipv4 rule file missing", f => f.V4RulesFileExists = false },
        { "boot id unavailable", f => f.BootId = "" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void Every_failed_check_writes_a_failed_status_and_exits_non_zero(string scenario, Action<Fixture> damage)
    {
        if (!OperatingSystem.IsLinux() || BashFactAttribute.BashPath is null) return;
        using var f = new Fixture();
        damage(f);

        var (exit, output) = f.Run();

        Assert.True(exit != 0, $"{scenario}: expected a non-zero exit. {output}");
        var status = f.ReadStatus();
        Assert.False(status.GetProperty("ok").GetBoolean(), scenario);
        Assert.True(status.GetProperty("failures").GetArrayLength() > 0, scenario);
        Assert.False(Evaluate(f).Ok, scenario);                                            // and the runtime refuses it
    }

    [LinuxBashFact]
    public void A_previously_good_status_is_replaced_by_a_failed_one_when_the_next_run_fails()
    {
        using var f = new Fixture();
        Assert.Equal(0, f.Run().ExitCode);
        Assert.True(Evaluate(f).Ok);

        f.V4Chain.RemoveAt(0);                                                             // the firewall drifted
        Assert.NotEqual(0, f.Run().ExitCode);

        Assert.False(f.ReadStatus().GetProperty("ok").GetBoolean());
        Assert.False(Evaluate(f).Ok);
    }

    [LinuxBashFact]
    public void A_verifier_that_is_killed_mid_run_leaves_the_in_progress_record_not_the_last_good_one()
    {
        using var f = new Fixture();
        Assert.Equal(0, f.Run().ExitCode);                                                 // a good record exists
        var goodStamp = f.ReadStatus().GetProperty("generatedAt").GetString();

        f.HangIn = "v4";                                                                   // iptables-save hangs
        f.Run(killAfterSeconds: 2, signal: "KILL");                                        // SIGKILL: no trap can run

        var status = f.ReadStatus();
        Assert.False(status.GetProperty("ok").GetBoolean());
        Assert.Contains("verification in progress", status.GetProperty("failures")[0].GetString());
        Assert.False(Evaluate(f).Ok);
        Assert.NotNull(goodStamp);
    }

    [LinuxBashFact]
    public void A_verifier_that_is_terminated_writes_a_failed_record_from_its_exit_trap()
    {
        using var f = new Fixture();
        f.HangIn = "v4";
        f.Run(killAfterSeconds: 2, signal: "TERM");

        var status = f.ReadStatus();
        Assert.False(status.GetProperty("ok").GetBoolean());
        Assert.False(Evaluate(f).Ok);
    }

    [LinuxBashFact]
    public void A_status_is_always_read_whole_while_the_verifier_rewrites_it_repeatedly()
    {
        // Atomic replace: a reader polling the file during repeated runs never sees an empty or partial document.
        using var f = new Fixture();
        Assert.Equal(0, f.Run().ExitCode);
        var stop = false;
        var reads = 0;
        var bad = new List<string>();
        var reader = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                try
                {
                    var text = File.ReadAllText(f.Status);
                    reads++;
                    try { JsonDocument.Parse(text); } catch (JsonException) { lock (bad) bad.Add(text); }
                }
                catch (FileNotFoundException) { lock (bad) bad.Add("<file missing>"); }   // the rename never leaves a gap
                catch (IOException) { }
            }
        });

        for (var i = 0; i < 12; i++) Assert.Equal(0, f.Run().ExitCode);
        Volatile.Write(ref stop, true);
        reader.Wait();

        Assert.True(reads > 10, $"only {reads} reads");
        Assert.Empty(bad);
    }

    [LinuxBashFact]
    public void xt_physdev_that_is_built_in_or_loadable_but_not_loaded_is_reported_as_available()
    {
        using var f = new Fixture();
        f.ProcModules = "";                                                                // not in /proc/modules, but modinfo knows it
        Assert.Equal(0, f.Run().ExitCode);
        Assert.Equal("available", f.ReadStatus().GetProperty("xtPhysdev").GetString());
        Assert.Equal("not-loaded", f.ReadStatus().GetProperty("brNetfilter").GetString());
        Assert.True(Evaluate(f).Ok);                                                       // br_netfilter is informational only
    }

    [LinuxBashFact]
    public void A_status_from_a_previous_boot_is_refused_by_the_runtime_even_though_the_script_wrote_it_correctly()
    {
        using var f = new Fixture();
        Assert.Equal(0, f.Run().ExitCode);
        var json = File.ReadAllText(f.Status);

        var result = FirewallStatusEvaluator.Evaluate(json, DateTimeOffset.UtcNow, "ffffffff-0000-4000-8000-000000000002", new FirewallExpectations(Sha(V4Rules), Sha(V6Rules), TimeSpan.FromSeconds(180)));

        Assert.False(result.Ok);
    }

    [LinuxBashFact]
    public void A_status_is_refused_by_the_runtime_when_the_rule_files_it_is_bound_to_are_not_the_expected_ones()
    {
        using var f = new Fixture();
        f.V4RulesFile = V4Rules + "# a comment someone added\n";                          // different bytes, same rules
        Assert.Equal(0, f.Run().ExitCode);

        var result = FirewallStatusEvaluator.Evaluate(File.ReadAllText(f.Status), DateTimeOffset.UtcNow, f.BootId, new FirewallExpectations(Sha(V4Rules), Sha(V6Rules), TimeSpan.FromSeconds(180)));

        Assert.False(result.Ok);
        Assert.Contains("IPv4", result.Reason);
    }

    // ---- M1: a status that cannot be written must not leave the last good verdict standing --------------------------------------------

    private static void AssertNoVerdictLeft(Fixture f)
    {
        Assert.False(File.Exists(f.Status), "the previous successful record must have been removed");
        // The reader treats a missing file as not verified.
        Assert.False(FirewallStatusEvaluator.Evaluate(null, DateTimeOffset.UtcNow, f.BootId, new FirewallExpectations(Sha(f.V4RulesFile), Sha(f.V6RulesFile), TimeSpan.FromSeconds(90))).Ok);
    }

    [LinuxBashFact]
    public void When_the_in_progress_record_cannot_be_written_the_previous_good_verdict_is_removed()
    {
        using var f = new Fixture();
        Assert.Equal(0, f.Run().ExitCode);
        Assert.True(Evaluate(f).Ok);                       // a good record exists

        f.MktempFailAt = 1;                                // the very first write (the invalidation) fails
        var (exit, output) = f.Run();

        Assert.NotEqual(0, exit);
        Assert.Contains("previous verdict removed", output);
        AssertNoVerdictLeft(f);
    }

    [LinuxBashFact]
    public void When_the_final_good_record_cannot_be_written_the_previous_good_verdict_is_removed()
    {
        using var f = new Fixture();
        Assert.Equal(0, f.Run().ExitCode);

        f.MktempFailAt = 2;                                // the invalidation succeeds, the verdict write fails
        var (exit, _) = f.Run();

        Assert.NotEqual(0, exit);
        AssertNoVerdictLeft(f);
    }

    [LinuxBashFact]
    public void When_a_failed_verdict_cannot_be_written_either_no_good_record_survives()
    {
        using var f = new Fixture();
        Assert.Equal(0, f.Run().ExitCode);

        f.V4Chain.RemoveAt(0);                             // the firewall drifted, so the verdict is "failed" ...
        f.MktempFailAt = 2;                                // ... and writing that verdict fails
        var (exit, _) = f.Run();

        Assert.NotEqual(0, exit);
        AssertNoVerdictLeft(f);
    }

    [LinuxBashFact]
    public void A_status_directory_that_cannot_even_be_created_fails_the_run_without_a_crash()
    {
        using var f = new Fixture();
        var blocker = Path.Combine(f.Dir, "run");
        File.WriteAllText(blocker, "a file where the status directory should be");

        var (exit, _) = f.Run();

        Assert.NotEqual(0, exit);
        Assert.True(File.Exists(blocker));                 // nothing was clobbered
    }

    [Fact]
    public void When_a_directory_cannot_be_written_AND_the_old_record_cannot_be_removed_the_reader_still_rejects_it_by_age()
    {
        // The limit of invalidation: nothing in a directory root cannot write can be repaired by the script. The unit then fails
        // (OnFailure= alerts) and the reader stops trusting the record when it is older than Runtime:FirewallStatusMaxAge.
        var old = FirewallStatusEvaluator.Evaluate(
            """{"schema":1,"ok":true,"generatedAt":"2026-11-16T14:00:00Z","bootId":"b","v4FileSha256":"1111111111111111111111111111111111111111111111111111111111111111","v6FileSha256":"2222222222222222222222222222222222222222222222222222222222222222","v4ChainSha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","v6ChainSha256":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","hostInput":true,"xtPhysdev":"loaded","failures":[]}""",
            new DateTimeOffset(2026, 11, 16, 14, 0, 0, TimeSpan.Zero).AddSeconds(91), "b",
            new FirewallExpectations(new string('1', 64), new string('2', 64), TimeSpan.FromSeconds(90)));
        Assert.False(old.Ok);
        Assert.Contains("stale", old.Reason);
    }

    // ---- M6 / L4 / M2 on the script ----------------------------------------------------------------------------------------------------

    [LinuxBashFact]
    public void A_host_without_ipv6_in_ufw_gets_a_clear_message_instead_of_a_baffling_one()
    {
        using var f = new Fixture();
        f.V6Ufw.Clear();                                   // no ufw6-before-input chain at all
        f.UfwDefaults = "# comment\nIPV6=no\n";

        Assert.NotEqual(0, f.Run().ExitCode);

        Assert.Contains("IPV6=no", string.Join(' ', f.ReadStatus().GetProperty("failures").EnumerateArray().Select(e => e.GetString())));
    }

    [LinuxBashFact]
    public void Failed_checks_are_written_with_journal_priorities_so_they_can_be_alerted_on()
    {
        using var f = new Fixture();
        f.V4Chain.RemoveAt(0);

        var (exit, output) = f.Run();

        Assert.NotEqual(0, exit);
        Assert.Contains("<3>FAIL:", output);                                                          // err, one per failed check
        Assert.Contains("<2>awid-firewall-verify: FIREWALL NOT VERIFIED", output);                    // crit, the summary
    }

    [Fact]
    public void Environment_overrides_are_unset_unless_the_testing_flag_is_set_and_before_anything_uses_them()
    {
        var raw = Raw();
        var guard = raw.IndexOf("if [ \"${AWID_VERIFY_TESTING:-}\" != 1 ]; then", StringComparison.Ordinal);
        var firstUse = raw.IndexOf("RULES_DIR=\"${AWID_FIREWALL_DIR", StringComparison.Ordinal);

        Assert.True(guard > 0 && guard < firstUse, "the guard must come before the first use of an override");
        foreach (var name in new[] { "AWID_FIREWALL_DIR", "AWID_STATUS_FILE", "AWID_BOOT_ID_FILE", "AWID_PROC_MODULES", "AWID_IPTABLES_SAVE", "AWID_IP6TABLES_SAVE", "AWID_MODINFO", "AWID_UFW_DEFAULTS" })
            Assert.Contains(name, raw[guard..firstUse]);        // every override is unset by the guard
    }

    [Fact]
    public void The_alert_unit_exists_is_wired_with_OnFailure_and_only_writes_a_critical_journal_entry()
    {
        var verify = File.ReadAllText(RepoFile("deploy-vm/awid-firewall-verify.service"));
        var alert = File.ReadAllText(RepoFile("deploy-vm/awid-firewall-verify-failed.service")).Replace("\r\n", "\n");

        Assert.Contains("OnFailure=awid-firewall-verify-failed.service", verify);
        Assert.Contains("Type=oneshot", alert);
        Assert.Contains("ExecStart=/usr/bin/systemd-cat -t awid-firewall-ALERT -p crit /usr/bin/echo", alert);
        Assert.DoesNotContain("iptables", alert);
        Assert.DoesNotContain("systemctl", alert);
        Assert.DoesNotContain("User=", alert.Replace("User=root", ""));   // runs as root only to write to the journal; it changes nothing
    }
}
