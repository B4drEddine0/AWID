using System.Text.Json;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>
/// The firewall verdict the Runtime Manager reads. Every doubt must be a failure: missing, malformed, failed, in progress,
/// stale, from the future, from another boot, bound to other rule files, or incomplete.
/// </summary>
public sealed class FirewallStatusTests
{
    private static readonly string V4 = new('1', 64);
    private static readonly string V6 = new('2', 64);
    private static readonly string Boot = "3c0d7a9e-0000-4000-8000-000000000001";
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 15, 0, 0, TimeSpan.Zero);
    private static readonly FirewallExpectations Expected = new(V4, V6, TimeSpan.FromSeconds(90));

    private static FirewallStatus Good() => new()
    {
        Schema = 1,
        Ok = true,
        GeneratedAt = Now.AddSeconds(-20),
        BootId = Boot,
        V4FileSha256 = V4,
        V6FileSha256 = V6,
        V4ChainSha256 = new string('a', 64),
        V6ChainSha256 = new string('b', 64),
        HostInput = true,
        XtPhysdev = "loaded",
        BrNetfilter = "loaded",
        Failures = [],
    };

    private static string Json(FirewallStatus s) => JsonSerializer.Serialize(s);

    private static FirewallStatusResult Evaluate(FirewallStatus s, DateTimeOffset? now = null, string? boot = null, FirewallExpectations? expected = null) =>
        FirewallStatusEvaluator.Evaluate(Json(s), now ?? Now, boot ?? Boot, expected ?? Expected);

    [Fact]
    public void A_current_good_status_bound_to_the_expected_files_is_accepted()
    {
        var result = Evaluate(Good());
        Assert.True(result.Ok, result.Reason);
    }

    [Fact]
    public void The_wire_format_the_script_writes_is_what_the_reader_parses()
    {
        // Exactly the layout deploy-vm/awid-firewall-verify.sh prints (keys, camelCase, ISO-8601 UTC timestamp).
        var json = $$"""
            {
              "schema": 1,
              "ok": true,
              "generatedAt": "2026-11-16T14:59:40Z",
              "bootId": "{{Boot}}",
              "v4FileSha256": "{{V4}}",
              "v6FileSha256": "{{V6}}",
              "v4ChainSha256": "{{new string('a', 64)}}",
              "v6ChainSha256": "{{new string('b', 64)}}",
              "hostInput": true,
              "xtPhysdev": "loaded",
              "brNetfilter": "not-loaded",
              "failures": []
            }
            """;
        Assert.True(FirewallStatusEvaluator.Evaluate(json, Now, Boot, Expected).Ok);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_or_empty_status_is_a_failure(string? json) =>
        Assert.False(FirewallStatusEvaluator.Evaluate(json, Now, Boot, Expected).Ok);

    [Theory]
    [InlineData("{")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    public void A_malformed_status_is_a_failure(string json)
    {
        var result = FirewallStatusEvaluator.Evaluate(json, Now, Boot, Expected);
        Assert.False(result.Ok);
    }

    [Fact]
    public void A_status_with_an_unknown_schema_is_a_failure() =>
        Assert.False(Evaluate(Good() with { Schema = 2 }).Ok);

    [Fact]
    public void A_failed_verification_is_a_failure_and_carries_the_reasons()
    {
        var result = Evaluate(Good() with { Ok = false, Failures = ["v4: live DOCKER-USER chain differs"] });
        Assert.False(result.Ok);
        Assert.Contains("differs", result.Reason);
    }

    [Fact]
    public void The_in_progress_record_the_script_writes_first_is_a_failure()
    {
        // The verifier invalidates the old verdict BEFORE it runs any check; a crash leaves this record behind.
        var inProgress = Good() with { Ok = false, V4FileSha256 = "", V6FileSha256 = "", V4ChainSha256 = "", V6ChainSha256 = "", HostInput = false, XtPhysdev = "missing", Failures = ["verification in progress"] };
        var result = Evaluate(inProgress);
        Assert.False(result.Ok);
        Assert.Contains("in progress", result.Reason);
    }

    [Fact]
    public void A_failed_record_with_no_failure_list_is_still_a_failure() =>
        Assert.False(Evaluate(Good() with { Ok = false, Failures = [] }).Ok);

    // ---- stale / future ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_status_exactly_at_the_maximum_age_is_accepted_and_one_second_older_is_stale()
    {
        Assert.True(Evaluate(Good() with { GeneratedAt = Now - Expected.MaxAge }).Ok);
        var stale = Evaluate(Good() with { GeneratedAt = Now - Expected.MaxAge - TimeSpan.FromSeconds(1) });
        Assert.False(stale.Ok);
        Assert.Contains("stale", stale.Reason);
    }

    [Fact]
    public void A_status_a_day_old_is_stale() => Assert.False(Evaluate(Good() with { GeneratedAt = Now.AddDays(-1) }).Ok);

    [Fact]
    public void A_status_stamped_in_the_future_is_rejected_beyond_a_small_clock_skew()
    {
        Assert.True(Evaluate(Good() with { GeneratedAt = Now + FirewallExpectations.FutureSkew }).Ok);
        Assert.False(Evaluate(Good() with { GeneratedAt = Now + FirewallExpectations.FutureSkew + TimeSpan.FromSeconds(1) }).Ok);
    }

    [Fact]
    public void A_status_without_a_timestamp_is_rejected() => Assert.False(Evaluate(Good() with { GeneratedAt = default }).Ok);

    // ---- boot binding ------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_status_written_during_an_earlier_boot_is_rejected() =>
        Assert.False(Evaluate(Good() with { BootId = "00000000-0000-4000-8000-0000000000ff" }).Ok);

    [Fact]
    public void An_unreadable_current_boot_id_fails_closed() =>
        Assert.False(FirewallStatusEvaluator.Evaluate(Json(Good()), Now, null, Expected).Ok);

    [Fact]
    public void The_boot_id_comparison_ignores_case_and_surrounding_whitespace() =>
        Assert.True(Evaluate(Good(), boot: "  " + Boot.ToUpperInvariant() + "\n").Ok);

    // ---- hash binding -------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_status_bound_to_a_different_ipv4_rule_file_is_rejected() =>
        Assert.False(Evaluate(Good() with { V4FileSha256 = new string('9', 64) }).Ok);

    [Fact]
    public void A_status_bound_to_a_different_ipv6_rule_file_is_rejected() =>
        Assert.False(Evaluate(Good() with { V6FileSha256 = new string('9', 64) }).Ok);

    [Fact]
    public void The_hash_comparison_ignores_case() =>
        Assert.True(Evaluate(Good() with { V4FileSha256 = new string('A', 64) }, expected: Expected with { V4FileSha256 = new string('a', 64) }).Ok);

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("not-a-hash")]
    public void Unconfigured_or_malformed_expected_hashes_make_the_runtime_refuse_everything(string configured)
    {
        var good = Json(Good());
        Assert.False(FirewallStatusEvaluator.Evaluate(good, Now, Boot, Expected with { V4FileSha256 = configured }).Ok);
        Assert.False(FirewallStatusEvaluator.Evaluate(good, Now, Boot, Expected with { V6FileSha256 = configured }).Ok);
    }

    [Fact]
    public void A_status_without_live_chain_hashes_is_rejected()
    {
        Assert.False(Evaluate(Good() with { V4ChainSha256 = "" }).Ok);
        Assert.False(Evaluate(Good() with { V6ChainSha256 = "short" }).Ok);
    }

    // ---- content --------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_status_without_the_host_input_rules_is_rejected() => Assert.False(Evaluate(Good() with { HostInput = false }).Ok);

    [Theory]
    [InlineData("loaded", true)]
    [InlineData("available", true)]
    [InlineData("missing", false)]
    [InlineData("", false)]
    public void The_physdev_module_must_be_loaded_or_available(string state, bool accepted) =>
        Assert.Equal(accepted, Evaluate(Good() with { XtPhysdev = state }).Ok);

    [Theory]
    [InlineData("loaded")]
    [InlineData("not-loaded")]
    public void br_netfilter_is_informational_only(string state) => Assert.True(Evaluate(Good() with { BrNetfilter = state }).Ok);

    // ---- the reader that wraps it (file system) --------------------------------------------------------------------------------

    private sealed class Clock(DateTimeOffset now) : TimeProvider { public DateTimeOffset Now { get; set; } = now; public override DateTimeOffset GetUtcNow() => Now; }

    private static (FirewallVerifier Verifier, string Dir, Clock Clock) Reader(Action<RuntimeOptions>? configure = null)
    {
        var dir = Directory.CreateTempSubdirectory("awid-fw-").FullName;
        File.WriteAllText(Path.Combine(dir, "boot_id"), Boot + "\n");
        var options = new RuntimeOptions
        {
            FirewallStatusFile = Path.Combine(dir, "status.json"),
            BootIdPath = Path.Combine(dir, "boot_id"),
            FirewallExpectedV4Sha256 = V4,
            FirewallExpectedV6Sha256 = V6,
        };
        configure?.Invoke(options);
        var clock = new Clock(Now);
        return (new FirewallVerifier(Options.Create(options), NullLogger<FirewallVerifier>.Instance, clock), dir, clock);
    }

    [Fact]
    public async Task The_verifier_accepts_a_good_status_file_and_rejects_it_once_it_goes_stale()
    {
        var (verifier, dir, clock) = Reader();
        File.WriteAllText(Path.Combine(dir, "status.json"), Json(Good()));

        Assert.True((await verifier.CheckAsync(default)).Ok);
        Assert.True(await verifier.VerifyAsync(default));

        clock.Now = Now.AddMinutes(10);   // the timer stopped or the verifier hung
        var stale = await verifier.CheckAsync(default);
        Assert.False(stale.Ok);
        Assert.Contains("stale", stale.Reason);
    }

    [Fact]
    public async Task A_missing_status_file_or_boot_id_is_a_failure()
    {
        var (verifier, dir, _) = Reader();
        Assert.False((await verifier.CheckAsync(default)).Ok);            // no status file yet

        File.WriteAllText(Path.Combine(dir, "status.json"), Json(Good()));
        File.Delete(Path.Combine(dir, "boot_id"));
        Assert.False((await verifier.CheckAsync(default)).Ok);            // no boot id
    }

    [Fact]
    public async Task An_implausibly_large_status_file_is_a_failure()
    {
        var (verifier, dir, _) = Reader();
        File.WriteAllText(Path.Combine(dir, "status.json"), new string(' ', 70_000) + Json(Good()));
        var result = await verifier.CheckAsync(default);
        Assert.False(result.Ok);
        Assert.Contains("large", result.Reason);
    }

    [Fact]
    public async Task A_status_file_that_group_or_others_can_write_is_not_trusted()
    {
        if (OperatingSystem.IsWindows()) return;   // no Unix modes there
        var (verifier, dir, _) = Reader();
        var path = Path.Combine(dir, "status.json");
        File.WriteAllText(path, Json(Good()));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        Assert.True((await verifier.CheckAsync(default)).Ok);              // 0644: the layout the script writes

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
        Assert.False((await verifier.CheckAsync(default)).Ok);             // 0646
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.GroupRead);
        Assert.False((await verifier.CheckAsync(default)).Ok);             // 0660
    }

    [Fact]
    public void The_runtime_defaults_match_the_unit_files_and_the_script()
    {
        var o = new RuntimeOptions();
        Assert.Equal("/run/awid-firewall/status.json", o.FirewallStatusFile);
        Assert.Equal(TimeSpan.FromSeconds(90), o.FirewallStatusMaxAge);    // three timer intervals of 30 s
        Assert.Equal("", o.FirewallExpectedV4Sha256);                       // not configured => the Runtime Manager refuses to start
    }

    [Fact]
    public void The_verifier_class_executes_no_process_and_so_needs_no_capability()
    {
        // Code only (comments explain what the old implementation did and mention iptables).
        var code = string.Join('\n', File.ReadAllLines(RepoFile("Awid.Runtime/FirewallVerifier.cs")).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Assert.DoesNotContain("Process", code, StringComparison.Ordinal);
        Assert.DoesNotContain("iptables", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("RequiredIpv4Rules", code, StringComparison.Ordinal);
    }

    private static string RepoFile(string relativePath, [System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));
}
