using System.Text.Json;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>
/// N7 and D6: the start-up checks run inside one time budget and a failure ends the start-up non-zero (so systemd's Restart=on-failure retries, which is how
/// the Runtime Manager recovers from a firewall verifier that was not ready); the in-process firewall gate is authoritative and recovers by itself when the
/// verifier does. D5: the quota check never pulls and uses only a digest-pinned image.
/// </summary>
public sealed class StartupAndVerifierTests
{
    private static StartupStep Ok(string name) => new(name, _ => Task.FromResult(true));
    private static StartupStep Fail(string name) => new(name, _ => Task.FromResult(false));

    // ---- the start-up budget ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task All_checks_passing_ends_with_exit_code_zero_and_runs_them_in_order()
    {
        var order = new List<string>();
        StartupStep Step(string n) => new(n, _ => { order.Add(n); return Task.FromResult(true); });

        var code = await StartupChecks.RunAsync([Step("a"), Step("b"), Step("c")], TimeSpan.FromSeconds(5), NullLogger.Instance);

        Assert.Equal(0, code);
        Assert.Equal(["a", "b", "c"], order);
    }

    [Fact]
    public async Task A_failing_check_stops_the_start_up_with_exit_code_one_and_later_checks_do_not_run()
    {
        var ran = false;
        var code = await StartupChecks.RunAsync([Ok("a"), Fail("firewall"), new("later", _ => { ran = true; return Task.FromResult(true); })], TimeSpan.FromSeconds(5), NullLogger.Instance);

        Assert.Equal(1, code);
        Assert.False(ran);
    }

    [Fact]
    public async Task A_check_that_throws_is_a_failure_not_a_crash()
    {
        var code = await StartupChecks.RunAsync([new("boom", _ => throw new InvalidOperationException("docker is down"))], TimeSpan.FromSeconds(5), NullLogger.Instance);
        Assert.Equal(1, code);
    }

    [Fact]
    public async Task A_check_that_outlasts_the_budget_ends_the_start_up_by_itself_within_the_budget()
    {
        var started = DateTime.UtcNow;
        var slow = new StartupStep("slow quota check", async ct => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return true; });

        var code = await StartupChecks.RunAsync([slow], TimeSpan.FromMilliseconds(300), NullLogger.Instance);

        Assert.Equal(1, code);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5), "the budget was not enforced");
    }

    [Fact]
    public async Task The_budget_holds_even_for_a_check_that_ignores_its_cancellation_token()
    {
        var stubborn = new StartupStep("ignores the token", async _ => { await Task.Delay(TimeSpan.FromSeconds(30)); return true; });
        var started = DateTime.UtcNow;

        var code = await StartupChecks.RunAsync([stubborn], TimeSpan.FromMilliseconds(300), NullLogger.Instance);

        Assert.Equal(1, code);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task The_budget_is_shared_by_all_checks_not_granted_to_each()
    {
        var steps = Enumerable.Range(0, 3).Select(i => new StartupStep($"s{i}", async ct => { await Task.Delay(200, ct); return true; })).ToArray();
        var code = await StartupChecks.RunAsync(steps, TimeSpan.FromMilliseconds(350), NullLogger.Instance);   // 3 x 200 ms > 350 ms
        Assert.Equal(1, code);
    }

    [Fact]
    public async Task A_start_up_that_failed_because_the_firewall_was_not_verified_succeeds_on_the_next_attempt_once_the_verifier_is_good()
    {
        // What Restart=on-failure does: run the whole start-up again. The firewall step reads the verifier's status each time.
        var verdictGood = false;
        var firewall = new StartupStep("host firewall is verified", _ => Task.FromResult(verdictGood));

        Assert.Equal(1, await StartupChecks.RunAsync([firewall], TimeSpan.FromSeconds(5), NullLogger.Instance));   // boot: the verifier has not reported yet
        verdictGood = true;                                                                                          // the verifier's timer ran
        Assert.Equal(0, await StartupChecks.RunAsync([firewall], TimeSpan.FromSeconds(5), NullLogger.Instance));
    }

    [Fact]
    public void Program_runs_every_check_through_the_budgeted_runner_in_the_documented_order()
    {
        var code = RepoSource.Code("Awid.Runtime/Program.cs");
        Assert.Contains("StartupChecks.RunAsync(steps, options.StartupTimeout", code);
        var order = new[] { "resource limits", "image policy", "capacity configuration", "host firewall is verified", "XFS pquota", "startup reconciliation" }
            .Select(s => code.IndexOf(s, StringComparison.Ordinal)).ToArray();
        Assert.All(order, i => Assert.True(i > 0));
        Assert.Equal(order.OrderBy(i => i), order);   // configuration first, the firewall before anything touches Docker, reconciliation last
    }

    // ---- the gate recovers with the verifier (D6) ------------------------------------------------------------------------------------------

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class GateFiles : IDisposable
    {
        private static readonly string V4 = new('1', 64), V6 = new('2', 64);
        private const string Boot = "3c0d7a9e-0000-4000-8000-000000000001";
        private readonly string _dir = Directory.CreateTempSubdirectory("awid-recover-").FullName;
        public Clock Clock { get; } = new(new DateTimeOffset(2026, 11, 16, 15, 0, 0, TimeSpan.Zero));
        public FirewallVerifier Gate { get; }
        public string Status => Path.Combine(_dir, "status.json");

        public GateFiles()
        {
            File.WriteAllText(Path.Combine(_dir, "boot_id"), Boot);
            Gate = new FirewallVerifier(Options.Create(new RuntimeOptions { FirewallStatusFile = Status, BootIdPath = Path.Combine(_dir, "boot_id"), FirewallExpectedV4Sha256 = V4, FirewallExpectedV6Sha256 = V6 }),
                NullLogger<FirewallVerifier>.Instance, Clock);
        }

        public void Write(bool ok, string[]? failures = null) => File.WriteAllText(Status, JsonSerializer.Serialize(new FirewallStatus
        {
            Schema = 1, Ok = ok, GeneratedAt = Clock.GetUtcNow(), BootId = Boot, V4FileSha256 = V4, V6FileSha256 = V6,
            V4ChainSha256 = new string('a', 64), V6ChainSha256 = new string('b', 64), HostInput = true, XtPhysdev = "loaded", BrNetfilter = "loaded", Failures = [.. failures ?? []],
        }));

        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task The_gate_closes_when_the_verifier_reports_failure_and_reopens_when_it_reports_good_again()
    {
        using var files = new GateFiles();
        files.Write(ok: true);
        Assert.True((await files.Gate.CheckAsync(default)).Ok);

        files.Clock.Advance(TimeSpan.FromSeconds(30));
        files.Write(ok: false, ["IPv4: live DOCKER-USER chain differs from docker-user.v4.rules (rules or order)"]);
        var closed = await files.Gate.CheckAsync(default);
        Assert.False(closed.Ok);
        Assert.Contains("DOCKER-USER chain differs", closed.Reason);

        files.Clock.Advance(TimeSpan.FromSeconds(30));
        files.Write(ok: true);                                       // the rules were repaired and the timer's next run is good
        Assert.True((await files.Gate.CheckAsync(default)).Ok);
    }

    [Fact]
    public async Task The_gate_closes_when_the_verifier_stops_running_and_reopens_when_it_runs_again()
    {
        using var files = new GateFiles();
        files.Write(ok: true);
        Assert.True((await files.Gate.CheckAsync(default)).Ok);

        files.Clock.Advance(TimeSpan.FromSeconds(95));              // no new record for longer than the 90 s maximum age: timer stopped, verifier hung, clock dead
        var stale = await files.Gate.CheckAsync(default);
        Assert.False(stale.Ok);
        Assert.Contains("stale", stale.Reason);

        files.Write(ok: true);
        Assert.True((await files.Gate.CheckAsync(default)).Ok);
    }

    [Fact]
    public async Task A_missing_status_file_is_closed_and_the_first_good_record_opens_the_gate()
    {
        using var files = new GateFiles();
        Assert.False((await files.Gate.CheckAsync(default)).Ok);
        files.Write(ok: true);
        Assert.True((await files.Gate.CheckAsync(default)).Ok);
    }

    [Fact]
    public async Task The_monitor_reports_the_failure_and_the_recovery()
    {
        using var files = new GateFiles();
        var logger = new CapturingLogger<FirewallMonitor>();
        var monitor = new FirewallMonitor(files.Gate, Options.Create(new RuntimeOptions()), logger);

        files.Write(ok: true);
        await monitor.CheckOnceAsync(default);
        files.Clock.Advance(TimeSpan.FromSeconds(30)); files.Write(ok: false, ["boom"]);
        await monitor.CheckOnceAsync(default);
        files.Clock.Advance(TimeSpan.FromSeconds(30)); files.Write(ok: true);
        var recovered = await monitor.CheckOnceAsync(default);

        Assert.True(recovered.Ok);
        Assert.Equal(1, logger.Count(Microsoft.Extensions.Logging.LogLevel.Critical));
        Assert.Contains(logger.Entries, e => e.Message.Contains("recovered"));
    }

    // ---- the quota check (D5) ------------------------------------------------------------------------------------------------------------

    private static readonly string Pinned = "docker.io/library/busybox@sha256:" + new string('a', 64);

    [Theory]
    [InlineData("", false)]
    [InlineData("busybox", false)]
    [InlineData("busybox:latest", false)]
    [InlineData("busybox:1.36", false)]
    [InlineData("docker.io/library/busybox:latest@", false)]
    [InlineData("docker.io/library/busybox@sha256:abc", false)]
    [InlineData("docker.io/library/busybox@sha256:" + "ABCDEF0000000000000000000000000000000000000000000000000000000000", false)]
    [InlineData("busybox@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]
    [InlineData("docker.io/library/busybox@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]
    public void The_quota_test_image_must_be_pinned_by_digest(string image, bool accepted) =>
        Assert.Equal(accepted, QuotaVerifier.ImageProblem(image) is null);

    private static QuotaVerifier Quota(FakeDocker docker, string image, TimeSpan? timeout = null) =>
        new(docker.Client, Options.Create(new RuntimeOptions { QuotaTestImage = image, QuotaTestTimeout = timeout ?? TimeSpan.FromSeconds(30) }), NullLogger<QuotaVerifier>.Instance);

    [Fact]
    public async Task An_unpinned_or_unset_image_fails_the_check_without_touching_docker()
    {
        var docker = new FakeDocker();
        Assert.False(await Quota(docker, "").VerifyAsync(default));
        Assert.False(await Quota(docker, "busybox:latest").VerifyAsync(default));
        Assert.Empty(docker.Calls);
    }

    [Fact]
    public async Task An_image_the_operator_has_not_pre_pulled_fails_the_check_and_is_never_pulled()
    {
        var docker = new FakeDocker { AutoRegistry = true };   // even if a registry could serve it

        var ok = await Quota(docker, Pinned).VerifyAsync(default);

        Assert.False(ok);
        Assert.Empty(docker.PullAuths);                                            // never pulled
        Assert.DoesNotContain(docker.Calls, c => c.StartsWith("Containers.Create"));
    }

    [Fact]
    public async Task A_test_that_does_not_finish_in_time_fails_the_check_and_removes_the_container()
    {
        var docker = new FakeDocker();
        docker.AddLocalImage(Pinned);
        docker.WaitBlock = new TaskCompletionSource().Task;   // the container never exits

        var ok = await Quota(docker, Pinned, TimeSpan.FromMilliseconds(300)).VerifyAsync(default);

        Assert.False(ok);
        Assert.DoesNotContain(docker.Containers.Keys, k => k.StartsWith("awid-quota-test-"));   // cleaned up
        Assert.Empty(docker.PullAuths);
    }

    [Fact]
    public async Task The_test_container_runs_the_configured_digest_with_no_network()
    {
        var docker = new FakeDocker();
        docker.AddLocalImage(Pinned);
        docker.WaitBlock = new TaskCompletionSource().Task;
        FakeDocker.FakeContainer? seen = null;
        docker.OnCreate = c => seen = c;

        await Quota(docker, Pinned, TimeSpan.FromMilliseconds(100)).VerifyAsync(default);

        Assert.Equal(Pinned, seen!.Parameters!.Image);
        Assert.Equal("none", seen.Parameters.HostConfig.NetworkMode);
    }

    [Fact]
    public void The_source_never_pulls_the_quota_image_or_names_a_tag()
    {
        var code = RepoSource.Code("Awid.Runtime/QuotaVerifier.cs");
        Assert.DoesNotContain("CreateImageAsync", code);
        Assert.DoesNotContain("busybox:latest", code);
    }
}
