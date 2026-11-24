using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>
/// Unit tests for <see cref="ReconciliationService"/>. In-memory fakes: no live database or Runtime Manager.
/// The rules that matter most: a start that is genuinely in flight is never marked stopped (N2), and a deployment the Runtime Manager does not know is
/// never simply marked stopped: it goes through the durable, confirmed-delete path (N1).
/// </summary>
public sealed class ReconciliationServiceTests
{
    private static (ReconciliationService Svc, FakeDeploymentRepository Repo, FakeRuntimeClient Runtime, FakeClock Clock) CreateSut(Action<DeployOptions>? configure = null)
    {
        var repo = new FakeDeploymentRepository();
        var runtime = new FakeRuntimeClient();
        var clock = new FakeClock();
        var (scopes, _) = Scopes(repo, runtime, clock);
        var options = new DeployOptions();
        configure?.Invoke(options);
        var svc = new ReconciliationService(scopes, Options.Create(options), clock, NullLogger<ReconciliationService>.Instance);
        return (svc, repo, runtime, clock);
    }

    private static Deployment Starting(string id, FakeClock clock, TimeSpan age) =>
        Row(id, DeploymentRepository.StatusStarting, createdAt: clock.GetUtcNow() - age);

    [Fact]
    public async Task Reconcile_no_ops_when_no_active_deployments()
    {
        var (svc, _, _, _) = CreateSut();
        await svc.ReconcileAsync(CancellationToken.None);   // completes without error on an empty repository
    }

    [Fact]
    public async Task Reconcile_skips_all_when_runtime_unavailable()
    {
        var (svc, repo, runtime, clock) = CreateSut();
        repo.Seed(Starting("d1", clock, TimeSpan.FromHours(1)));
        runtime.Available = false;

        await svc.ReconcileAsync(CancellationToken.None);

        var d = repo.Find("d1")!;
        Assert.Equal(DeploymentRepository.StatusStarting, d.Status);
        Assert.Null(d.StoppedAt);
    }

    [Fact]
    public async Task A_start_still_in_flight_is_not_marked_stopped_when_the_runtime_does_not_know_it_yet()
    {
        // The row is young: the start request may be queued or still pulling. The Runtime Manager answers 404 until it has registered the start.
        var (svc, repo, runtime, clock) = CreateSut();
        repo.Seed(Starting("young", clock, TimeSpan.FromMinutes(9)));
        runtime.SetStatus("young", null);

        await svc.ReconcileAsync(CancellationToken.None);

        var d = repo.Find("young")!;
        Assert.Null(d.StoppedAt);
        Assert.Equal(DeploymentRepository.StatusStarting, d.Status);
        Assert.Empty(runtime.StopCalls);
    }

    [Theory]
    [InlineData(DeploymentStatus.Running, true)]
    [InlineData(DeploymentStatus.Failed, true)]
    [InlineData(DeploymentStatus.CrashLooping, true)]
    [InlineData(DeploymentStatus.Starting, false)]
    public async Task A_deployment_the_runtime_reports_past_its_start_is_marked_as_created_even_if_the_create_handler_died(DeploymentStatus reported, bool marked)
    {
        // The Deploy API restarted in the middle of a create: the row has no marker, so it could never be updated. Starting is the one status that still means "in flight".
        var (svc, repo, runtime, clock) = CreateSut();
        var row = Starting("orphaned-create", clock, TimeSpan.FromMinutes(1));
        row.CreationCompletedAt = null;
        repo.Seed(row);
        runtime.SetStatus("orphaned-create", RuntimeStatus("orphaned-create", reported));

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Equal(marked, repo.Find("orphaned-create")!.CreationCompletedAt is not null);
    }

    [Fact]
    public async Task A_start_the_runtime_reports_as_Starting_is_left_alone_however_old_it_is()
    {
        var (svc, repo, runtime, clock) = CreateSut();
        repo.Seed(Starting("pulling", clock, TimeSpan.FromHours(2)));
        runtime.SetStatus("pulling", RuntimeStatus("pulling", DeploymentStatus.Starting));   // the Runtime Manager holds the in-flight start

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Null(repo.Find("pulling")!.StoppedAt);
    }

    [Fact]
    public async Task A_start_that_never_completed_becomes_failed_and_is_cleaned_up_through_the_durable_path()
    {
        var (svc, repo, runtime, clock) = CreateSut();
        repo.Seed(Starting("stale", clock, TimeSpan.FromMinutes(11)));   // older than the 10 minute grace
        runtime.SetStatus("stale", null);

        await svc.ReconcileAsync(CancellationToken.None);

        var d = repo.Find("stale")!;
        Assert.Equal(DeploymentRepository.StatusFailed, d.Status);
        Assert.NotNull(d.StoppedAt);               // terminal: no longer counts against the user's limit
        Assert.Null(d.DeleteConfirmedAt);          // but NOT "done": the Runtime Manager has not confirmed a cleanup
        Assert.Contains(d, await repo.GetPendingDeletionsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task A_deployment_the_runtime_has_lost_is_queued_for_confirmed_deletion_not_simply_stopped()
    {
        var (svc, repo, runtime, clock) = CreateSut();
        repo.Seed(Row("orphan", DeploymentRepository.StatusRunning));
        runtime.SetStatus("orphan", null);

        await svc.ReconcileAsync(CancellationToken.None);

        var d = repo.Find("orphan")!;
        Assert.Equal(DeploymentRepository.StatusDeleting, d.Status);
        Assert.NotNull(d.StoppedAt);
        Assert.Null(d.DeleteConfirmedAt);
    }

    [Fact]
    public async Task Reconcile_updates_status_when_runtime_reports_running()
    {
        var (svc, repo, runtime, clock) = CreateSut();
        repo.Seed(Starting("d2", clock, TimeSpan.FromMinutes(1)));
        runtime.SetStatus("d2", RuntimeStatus("d2", DeploymentStatus.Running));

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Equal(DeploymentRepository.StatusRunning, repo.Find("d2")!.Status);
    }

    [Fact]
    public async Task Reconcile_updates_status_to_crashlooping()
    {
        var (svc, repo, runtime, _) = CreateSut();
        repo.Seed(Row("d3", DeploymentRepository.StatusRunning));
        runtime.SetStatus("d3", RuntimeStatus("d3", DeploymentStatus.CrashLooping) with { LastError = "OOM" });

        await svc.ReconcileAsync(CancellationToken.None);

        var d = repo.Find("d3")!;
        Assert.Equal(DeploymentRepository.StatusCrashLooping, d.Status);
        Assert.Equal("OOM", d.LastError);
    }

    [Fact]
    public async Task Reconcile_does_not_update_when_status_already_matches()
    {
        var (svc, repo, runtime, _) = CreateSut();
        repo.Seed(Row("d4", DeploymentRepository.StatusRunning));
        runtime.SetStatus("d4", RuntimeStatus("d4", DeploymentStatus.Running));
        var writes = 0;
        repo.OnWrite = _ => writes++;

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Equal(0, writes);
        Assert.Null(repo.Find("d4")!.StoppedAt);
    }

    // ---- the orphan sweep (Stage 1.4) --------------------------------------------------------------------------------------------------------

    private static Deployment Gone(string id, bool confirmed = true)
    {
        var row = Row(id, confirmed ? DeploymentRepository.StatusStopped : DeploymentRepository.StatusDeleting);
        row.StoppedAt = DateTimeOffset.UtcNow.AddHours(-1);
        row.DeleteConfirmedAt = confirmed ? DateTimeOffset.UtcNow.AddHours(-1) : null;
        return row;
    }

    [Fact]
    public async Task A_deployment_the_runtime_still_holds_although_its_deletion_was_confirmed_is_removed()
    {
        // The late start that outran its delete, a handler that died, a Runtime Manager restart: the database says nobody wants it.
        var (svc, repo, runtime, _) = CreateSut();
        repo.Seed(Gone("orphan1"));
        runtime.Held = ["orphan1"];

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Equal(["orphan1"], runtime.StopCalls);
    }

    [Fact]
    public async Task The_sweep_runs_even_when_no_row_is_active()
    {
        var (svc, repo, runtime, _) = CreateSut();   // GetAllActive is empty: the old early return would have skipped everything
        repo.Seed(Gone("orphan2"));
        runtime.Held = ["orphan2"];

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Single(runtime.StopCalls);
    }

    [Fact]
    public async Task A_wanted_deployment_is_never_swept()
    {
        var (svc, repo, runtime, clock) = CreateSut();
        repo.Seed(Row("alive", DeploymentRepository.StatusRunning));
        repo.Seed(Starting("starting", clock, TimeSpan.FromMinutes(1)));
        runtime.Held = ["alive", "starting"];
        runtime.SetStatus("alive", RuntimeStatus("alive", DeploymentStatus.Running));
        runtime.SetStatus("starting", RuntimeStatus("starting", DeploymentStatus.Starting));

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Empty(runtime.StopCalls);
    }

    [Fact]
    public async Task A_deletion_that_is_still_pending_is_left_to_the_retry_loop()
    {
        var (svc, repo, runtime, _) = CreateSut();
        repo.Seed(Gone("pending1", confirmed: false));
        runtime.Held = ["pending1"];

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Empty(runtime.StopCalls);   // StoppedAt set but not confirmed: DeletionRetryService owns it
    }

    [Fact]
    public async Task A_deployment_with_no_row_is_not_removed_by_default_because_it_may_be_a_restored_database()
    {
        var (svc, repo, runtime, _) = CreateSut();
        runtime.Held = ["no-such-row"];
        repo.Seed(Row("other", DeploymentRepository.StatusRunning));

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Empty(runtime.StopCalls);   // logged critically, never deleted on a guess
    }

    [Fact]
    public async Task A_deployment_with_no_row_is_removed_only_when_the_operator_asked_for_it()
    {
        var (svc, repo, runtime, _) = CreateSut(o => o.RemoveUnknownDeployments = true);
        runtime.Held = ["no-such-row"];

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Equal(["no-such-row"], runtime.StopCalls);
    }

    [Fact]
    public async Task When_the_runtime_cannot_list_what_it_holds_nothing_is_swept_and_the_status_reconciliation_goes_on()
    {
        var (svc, repo, runtime, clock) = CreateSut();
        repo.Seed(Gone("orphan3"));
        repo.Seed(Starting("s1", clock, TimeSpan.FromMinutes(1)));
        runtime.Held = null;                                                          // the list call fails
        runtime.SetStatus("s1", RuntimeStatus("s1", DeploymentStatus.Running));

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Empty(runtime.StopCalls);
        Assert.Equal(DeploymentRepository.StatusRunning, repo.Find("s1")!.Status);   // the rest of the reconciliation still ran
    }

    [Fact]
    public async Task One_failing_removal_does_not_stop_the_sweep_and_is_retried_at_the_next_pass()
    {
        var (svc, repo, runtime, _) = CreateSut();
        repo.Seed(Gone("o-a")); repo.Seed(Gone("o-b"));
        runtime.Held = ["o-a", "o-b"];
        runtime.StopFailures.Enqueue(new RuntimeException("down"));

        await svc.ReconcileAsync(CancellationToken.None);
        Assert.Equal(["o-a", "o-b"], runtime.StopCalls);                              // the second was still attempted

        await svc.ReconcileAsync(CancellationToken.None);
        Assert.Equal(4, runtime.StopCalls.Count);                                     // and both are asked again next time (idempotent)
    }

    [Fact]
    public async Task A_confirmed_row_stays_confirmed_after_an_orphan_is_removed_again()
    {
        var (svc, repo, runtime, _) = CreateSut();
        var row = Gone("o-c");
        repo.Seed(row);
        runtime.Held = ["o-c"];
        var confirmedAt = row.DeleteConfirmedAt;

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Equal(confirmedAt, repo.Find("o-c")!.DeleteConfirmedAt);
        Assert.Equal(DeploymentRepository.StatusStopped, repo.Find("o-c")!.Status);
    }

    // ---- recovery of stopped deployments (Stage 1.5) -----------------------------------------------------------------------------------------

    private static Deployment Wanted(string id, string status = DeploymentRepository.StatusRunning)
    {
        var row = Row(id, status);
        row.Port = 9090; row.MemoryMb = 128; row.CpuCores = 0.5; row.DiskMb = 256; row.HealthCheckPath = "/ready";
        row.EnvVarsJson = """{"DATABASE_URL":"postgres://x","MODE":"a=b"}""";
        return row;
    }

    [Fact]
    public async Task A_deployment_the_database_wants_and_the_runtime_reports_stopped_is_started_again_from_its_row()
    {
        var (svc, repo, runtime, _) = CreateSut();
        var row = Wanted("rec1");
        repo.Seed(row);
        runtime.SetStatus("rec1", RuntimeStatus("rec1", DeploymentStatus.Stopped));

        await svc.ReconcileAsync(CancellationToken.None);

        var start = Assert.Single(runtime.StartCalls);
        Assert.Equal(("rec1", "test-app", row.ImageRef, row.UserId.ToString("D"), 9090, 128, 0.5, 256, 128, "/ready"),
                     (start.DeploymentId, start.DeploymentName, start.ImageRef, start.OwnerId, start.Port, start.MemoryMb, start.CpuCores, start.DiskMb, start.PidsLimit, start.HealthCheckPath));
        Assert.Equal("postgres://x", start.EnvVars["DATABASE_URL"]);
        Assert.Equal("a=b", start.EnvVars["MODE"]);
        Assert.Equal(DeploymentRepository.StatusStarting, repo.Find("rec1")!.Status);   // not the stale "stopped"
    }

    [Theory]
    [InlineData(DeploymentStatus.Running)]
    [InlineData(DeploymentStatus.Starting)]
    [InlineData(DeploymentStatus.CrashLooping)]
    [InlineData(DeploymentStatus.Failed)]
    [InlineData(DeploymentStatus.Stopping)]
    public async Task Only_a_stopped_deployment_is_started_again(DeploymentStatus runtimeStatus)
    {
        var (svc, repo, runtime, _) = CreateSut();
        repo.Seed(Wanted("rec2"));
        runtime.SetStatus("rec2", RuntimeStatus("rec2", runtimeStatus));

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Empty(runtime.StartCalls);
    }

    [Fact]
    public async Task A_deployment_that_keeps_stopping_is_tried_a_bounded_number_of_times_then_marked_crashlooping()
    {
        var (svc, repo, runtime, _) = CreateSut(o => o.RecoveryMaxAttempts = 3);
        repo.Seed(Wanted("rec3"));
        runtime.SetStatus("rec3", RuntimeStatus("rec3", DeploymentStatus.Stopped));
        runtime.StartBehavior = (_, _) => Task.FromException<StartResponse>(new RuntimeException("start failed", System.Net.HttpStatusCode.InternalServerError));

        for (var i = 0; i < 8; i++) await svc.ReconcileAsync(CancellationToken.None);

        Assert.Equal(3, runtime.StartCalls.Count);                                       // then it is left alone
        var row = repo.Find("rec3")!;
        Assert.Equal(DeploymentRepository.StatusCrashLooping, row.Status);
        Assert.Contains("3 automatic restarts", row.LastError);
        Assert.Null(row.StoppedAt);                                                      // still the user's deployment, awaiting their decision
    }

    [Fact]
    public async Task A_deployment_that_is_seen_running_again_starts_its_count_over()
    {
        var (svc, repo, runtime, _) = CreateSut(o => o.RecoveryMaxAttempts = 2);
        repo.Seed(Wanted("rec4"));
        runtime.StartBehavior = (_, _) => Task.FromException<StartResponse>(new RuntimeException("start failed", System.Net.HttpStatusCode.InternalServerError));

        for (var round = 0; round < 3; round++)
        {
            runtime.SetStatus("rec4", RuntimeStatus("rec4", DeploymentStatus.Stopped));
            await svc.ReconcileAsync(CancellationToken.None);                             // attempt
            runtime.SetStatus("rec4", RuntimeStatus("rec4", DeploymentStatus.Running));
            await svc.ReconcileAsync(CancellationToken.None);                             // it is up: the count starts over
        }

        Assert.Equal(3, runtime.StartCalls.Count);
        Assert.NotEqual(DeploymentRepository.StatusCrashLooping, repo.Find("rec4")!.Status);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable)]   // firewall verdict, capacity: not the deployment's fault
    [InlineData(System.Net.HttpStatusCode.Conflict)]
    public async Task A_refusal_that_says_not_now_is_not_counted_against_the_deployment(System.Net.HttpStatusCode refusal)
    {
        var (svc, repo, runtime, _) = CreateSut(o => o.RecoveryMaxAttempts = 2);
        repo.Seed(Wanted("rec5"));
        runtime.SetStatus("rec5", RuntimeStatus("rec5", DeploymentStatus.Stopped));
        runtime.StartBehavior = (_, _) => Task.FromException<StartResponse>(new RuntimeException("not now", refusal, "the firewall is not verified"));

        for (var i = 0; i < 6; i++) await svc.ReconcileAsync(CancellationToken.None);

        Assert.Equal(6, runtime.StartCalls.Count);                                        // tried every pass, never given up on
        Assert.NotEqual(DeploymentRepository.StatusCrashLooping, repo.Find("rec5")!.Status);
    }

    [Fact]
    public async Task Recovery_can_be_switched_off()
    {
        var (svc, repo, runtime, _) = CreateSut(o => o.RecoveryMaxAttempts = 0);
        repo.Seed(Wanted("rec6"));
        runtime.SetStatus("rec6", RuntimeStatus("rec6", DeploymentStatus.Stopped));

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Empty(runtime.StartCalls);
        Assert.Equal(DeploymentRepository.StatusStopped, repo.Find("rec6")!.Status);      // reported as before
    }

    [Fact]
    public async Task A_stored_environment_that_cannot_be_read_is_never_guessed_at()
    {
        var (svc, repo, runtime, _) = CreateSut();
        var row = Wanted("rec7");
        row.EnvVarsJson = "{not json";
        repo.Seed(row);
        runtime.SetStatus("rec7", RuntimeStatus("rec7", DeploymentStatus.Stopped));

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Empty(runtime.StartCalls);
    }

    [Fact]
    public async Task A_delete_that_overtakes_the_recovery_is_re_asserted()
    {
        var (svc, repo, runtime, _) = CreateSut();
        repo.Seed(Wanted("rec8"));
        runtime.SetStatus("rec8", RuntimeStatus("rec8", DeploymentStatus.Stopped));
        runtime.StartBehavior = (req, _) =>
        {
            repo.Find("rec8")!.StoppedAt = DateTimeOffset.UtcNow;                         // the user deleted it while it was being started
            repo.Find("rec8")!.Status = DeploymentRepository.StatusDeleting;
            return Task.FromResult(new StartResponse { DeploymentId = req.DeploymentId, ContainerId = "c", PublicUrl = "https://x" });
        };

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Equal(["rec8"], runtime.StopCalls);                                         // what the recovery created is removed again
        Assert.Equal(DeploymentRepository.StatusStopped, repo.Find("rec8")!.Status);
    }

    [Fact]
    public async Task A_deleted_deployment_is_never_recovered()
    {
        var (svc, repo, runtime, _) = CreateSut();
        repo.Seed(Gone("rec9"));
        runtime.SetStatus("rec9", RuntimeStatus("rec9", DeploymentStatus.Stopped));
        runtime.Held = ["rec9"];

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Empty(runtime.StartCalls);
    }

    [Fact]
    public async Task Reconcile_ignores_deployments_that_are_already_stopped()
    {
        var (svc, repo, runtime, _) = CreateSut();
        var stopped = Row("stopped1", DeploymentRepository.StatusStopped);
        stopped.StoppedAt = DateTimeOffset.UtcNow;
        stopped.DeleteConfirmedAt = DateTimeOffset.UtcNow;
        repo.Seed(stopped);
        runtime.SetStatus("stopped1", RuntimeStatus("stopped1", DeploymentStatus.Running));   // would be wrong to copy

        await svc.ReconcileAsync(CancellationToken.None);

        Assert.Equal(DeploymentRepository.StatusStopped, repo.Find("stopped1")!.Status);
    }
}
