using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>
/// N1 (Deploy API side): deletion INTENT is recorded durably first; the row leaves "deleting" only when the Runtime Manager confirms (204/404); an unconfirmed
/// delete is retried across restarts of the Deploy API until it is confirmed; the user is told 202 until then and 204 after.
/// </summary>
public sealed class DurableDeletionDeployTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";

    private static Deployment Seed(DeployApp app, string status = DeploymentRepository.StatusRunning)
    {
        var row = Row(Id, status);
        app.Repo.Seed(row);
        return row;
    }

    private static async Task<HttpResponseMessage> DeleteAsync(DeployApp app, string id = Id, Guid? user = null) =>
        await app.Client.SendAsync(app.Request(HttpMethod.Delete, $"/api/deploy/deployments/{id}", user: user));

    // ---- the endpoint -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_confirmed_delete_is_204_and_the_row_is_stopped_and_confirmed()
    {
        await using var app = DeployApp.Start();
        Seed(app);

        var response = await DeleteAsync(app);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var row = app.Repo.Find(Id)!;
        Assert.Equal(DeploymentRepository.StatusStopped, row.Status);
        Assert.NotNull(row.StoppedAt);
        Assert.NotNull(row.DeleteConfirmedAt);
        Assert.Equal([Id], app.Runtime.StopCalls);
    }

    [Fact]
    public async Task The_intent_is_recorded_before_the_runtime_manager_is_asked()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        (DateTimeOffset? StoppedAt, string Status, DateTimeOffset? Confirmed)? seenByTheRuntime = null;   // a snapshot: the row object is mutated later
        app.Runtime.StopBehavior = (id, _) => { var r = app.Repo.Find(id)!; seenByTheRuntime = (r.StoppedAt, r.Status, r.DeleteConfirmedAt); return Task.CompletedTask; };

        await DeleteAsync(app);

        Assert.NotNull(seenByTheRuntime!.Value.StoppedAt);              // a crash right here would still leave the delete recorded ...
        Assert.Equal(DeploymentRepository.StatusDeleting, seenByTheRuntime.Value.Status);
        Assert.Null(seenByTheRuntime.Value.Confirmed);                  // ... and unconfirmed
    }

    [Theory]
    [InlineData("runtime")]       // the Runtime Manager answered with an error
    [InlineData("transport")]     // no answer at all (socket gone, connection reset)
    [InlineData("timeout")]       // no answer in time
    [InlineData("unexpected")]    // anything else
    public async Task A_delete_the_runtime_manager_did_not_confirm_is_202_and_stays_deleting(string failure)
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Runtime.StopFailures.Enqueue(failure switch
        {
            "runtime" => new RuntimeException("Runtime Manager rejected stop request (500)", HttpStatusCode.InternalServerError),
            "transport" => new RuntimeException("Runtime Manager stop request failed: SocketException", new System.Net.Sockets.SocketException()),
            "timeout" => new RuntimeException("Runtime Manager stop request timed out after 60 s"),
            _ => new InvalidOperationException("something unexpected"),
        });

        var response = await DeleteAsync(app);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("deleting", body.GetProperty("status").GetString());
        var row = app.Repo.Find(Id)!;
        Assert.Equal(DeploymentRepository.StatusDeleting, row.Status);
        Assert.NotNull(row.StoppedAt);                                  // it no longer counts against the limit
        Assert.Null(row.DeleteConfirmedAt);                             // and it is NOT reported as done
        Assert.Contains(row, await app.Repo.GetPendingDeletionsAsync(10, default));
    }

    [Fact]
    public async Task Repeating_the_delete_retries_the_runtime_manager_and_returns_204_once_it_confirms()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Runtime.StopFailures.Enqueue(new RuntimeException("down"));

        Assert.Equal(HttpStatusCode.Accepted, (await DeleteAsync(app)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(app)).StatusCode);      // the second attempt reaches the Runtime Manager again

        Assert.Equal(2, app.Runtime.StopCalls.Count);
        Assert.NotNull(app.Repo.Find(Id)!.DeleteConfirmedAt);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(app)).StatusCode);      // confirmed: nothing more to do
        Assert.Equal(2, app.Runtime.StopCalls.Count);
    }

    [Fact]
    public async Task A_delete_that_was_unconfirmed_is_never_answered_204_without_asking_again()
    {
        // The old behaviour: a stopped row returned 204 at once, so a failed teardown could never be retried by the user.
        await using var app = DeployApp.Start();
        var row = Seed(app, DeploymentRepository.StatusDeleting);
        row.StoppedAt = DateTimeOffset.UtcNow;                          // intent recorded earlier, Runtime Manager never confirmed
        app.Runtime.StopFailures.Enqueue(new RuntimeException("still down"));

        var response = await DeleteAsync(app);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Single(app.Runtime.StopCalls);
    }

    [Fact]
    public async Task A_deletion_request_for_another_users_deployment_or_a_missing_one_is_404_and_touches_nothing()
    {
        await using var app = DeployApp.Start();
        Seed(app);

        Assert.Equal(HttpStatusCode.NotFound, (await DeleteAsync(app, user: Guid.NewGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await DeleteAsync(app, id: new string('f', 32))).StatusCode);

        Assert.Empty(app.Runtime.StopCalls);
        Assert.Null(app.Repo.Find(Id)!.StoppedAt);
    }

    [Fact]
    public async Task A_deleting_deployment_is_reported_from_its_record_not_from_a_container_that_is_about_to_go()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Runtime.StopFailures.Enqueue(new RuntimeException("down"));
        await DeleteAsync(app);
        app.Runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));   // the container still runs until the teardown completes

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}"));

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("deleting", body.GetProperty("status").GetString());          // not "running"
    }

    [Fact]
    public async Task A_deleting_deployment_is_not_listed()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Runtime.StopFailures.Enqueue(new RuntimeException("down"));
        await DeleteAsync(app);

        var list = await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/deploy/deployments"));

        Assert.DoesNotContain(Id, await list.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Reading_another_users_deployment_is_404()
    {
        await using var app = DeployApp.Start();
        Seed(app);

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}", user: Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task The_logs_without_a_tail_use_the_default_of_100_instead_of_failing_model_binding()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Runtime.Logs = "line";

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}/logs"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((Id, 100), Assert.Single(app.Runtime.LogCalls));
    }

    [Theory]
    [InlineData("tail=250", 250)]
    [InlineData("tail=0", 100)]
    [InlineData("tail=-5", 100)]
    [InlineData("tail=5000", 5000)]
    [InlineData("tail=999999", 5000)]
    public async Task An_explicit_tail_is_kept_defaulted_when_not_positive_and_capped_at_5000(string query, int expected)
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Runtime.Logs = "line";

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}/logs?{query}"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((Id, expected), Assert.Single(app.Runtime.LogCalls));
    }

    [Fact]
    public async Task Reading_the_logs_of_another_users_deployment_is_404()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Runtime.Logs = "the owner's log lines";   // there is something to leak

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}/logs?tail=100", user: Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("log lines", await response.Content.ReadAsStringAsync());
        Assert.Empty(app.Runtime.LogCalls);   // ownership is decided before the Runtime Manager is asked for anything
    }

    // ---- the retry loop (across restarts) -------------------------------------------------------------------------------------------

    private static (DeletionRetryService Svc, FakeDeploymentRepository Repo, FakeRuntimeClient Runtime, FakeClock Clock) Retry(
        FakeDeploymentRepository? repo = null, FakeRuntimeClient? runtime = null, FakeClock? clock = null, Action<DeployOptions>? configure = null)
    {
        repo ??= new FakeDeploymentRepository();
        runtime ??= new FakeRuntimeClient();
        clock ??= new FakeClock();
        var (scopes, _) = Scopes(repo, runtime, clock);
        var options = new DeployOptions();
        configure?.Invoke(options);
        return (new DeletionRetryService(scopes, Options.Create(options), clock, NullLogger<DeletionRetryService>.Instance), repo, runtime, clock);
    }

    private static Deployment Pending(string id, FakeClock clock, string status = DeploymentRepository.StatusDeleting)
    {
        var row = Row(id, status);
        row.StoppedAt = clock.GetUtcNow();
        return row;
    }

    [Fact]
    public async Task The_retry_loop_confirms_every_pending_deletion()
    {
        var (svc, repo, runtime, clock) = Retry();
        repo.Seed(Pending("d1", clock)); repo.Seed(Pending("d2", clock));

        var confirmed = await svc.RunOnceAsync(default);

        Assert.Equal(2, confirmed);
        Assert.All(repo.All, d => Assert.NotNull(d.DeleteConfirmedAt));
        Assert.Equal(["d1", "d2"], runtime.StopCalls.OrderBy(x => x).ToArray());
    }

    [Fact]
    public async Task A_deletion_unconfirmed_when_the_deploy_api_stopped_is_completed_by_a_new_instance_after_a_restart()
    {
        // Instance 1 recorded the intent and died before (or while) asking. The new instance, with no memory at all, finds the row in the database.
        var repo = new FakeDeploymentRepository();
        var clock = new FakeClock();
        repo.Seed(Pending("d1", clock));
        var runtime = new FakeRuntimeClient();

        var (restarted, _, _, _) = Retry(repo, runtime, clock);
        await restarted.RunOnceAsync(default);

        Assert.NotNull(repo.Find("d1")!.DeleteConfirmedAt);
        Assert.Equal(["d1"], runtime.StopCalls);
    }

    [Fact]
    public async Task A_delete_that_keeps_failing_is_retried_until_the_runtime_manager_confirms_with_a_growing_back_off()
    {
        var (svc, repo, runtime, clock) = Retry();
        repo.Seed(Pending("d1", clock));
        runtime.StopFailures.Enqueue(new RuntimeException("down"));
        runtime.StopFailures.Enqueue(new RuntimeException("down"));

        Assert.Equal(0, await svc.RunOnceAsync(default));                       // failure 1 -> next attempt not before 60 s (30 s x 2)
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(0, await svc.RunOnceAsync(default));                       // too early: skipped, not even asked
        Assert.Single(runtime.StopCalls);

        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(0, await svc.RunOnceAsync(default));                       // asked again: failure 2 -> next not before 120 s
        Assert.Equal(2, runtime.StopCalls.Count);

        clock.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal(0, await svc.RunOnceAsync(default));                       // still backing off
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, await svc.RunOnceAsync(default));                       // the Runtime Manager is back: confirmed

        Assert.NotNull(repo.Find("d1")!.DeleteConfirmedAt);
        Assert.Equal(3, runtime.StopCalls.Count);
    }

    [Fact]
    public async Task The_back_off_is_capped()
    {
        var (svc, repo, runtime, clock) = Retry(configure: o => { o.DeletionRetryInterval = TimeSpan.FromSeconds(30); o.DeletionRetryMaxBackoff = TimeSpan.FromMinutes(5); });
        repo.Seed(Pending("d1", clock));
        for (var i = 0; i < 12; i++) runtime.StopFailures.Enqueue(new RuntimeException("down"));

        for (var i = 0; i < 12; i++) { await svc.RunOnceAsync(default); clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1)); }

        Assert.Equal(12, runtime.StopCalls.Count);                              // never waits longer than the cap between attempts
    }

    [Fact]
    public async Task A_down_runtime_manager_is_not_hammered_one_row_after_another()
    {
        var (svc, repo, runtime, clock) = Retry();
        for (var i = 0; i < 20; i++) repo.Seed(Pending($"d{i:00}", clock));
        runtime.StopBehavior = (_, _) => throw new RuntimeException("down");

        await svc.RunOnceAsync(default);

        Assert.Equal(3, runtime.StopCalls.Count);                               // the pass gives up after three consecutive failures
    }

    [Fact]
    public async Task A_404_from_the_runtime_manager_counts_as_confirmed()
    {
        // RuntimeClient.StopAsync returns normally for 404 (see RuntimeClientTests); the confirmation is therefore recorded.
        var (svc, repo, runtime, clock) = Retry();
        repo.Seed(Pending("gone", clock));

        await svc.RunOnceAsync(default);

        Assert.NotNull(repo.Find("gone")!.DeleteConfirmedAt);
    }

    [Fact]
    public async Task Confirmed_rows_and_active_rows_are_never_touched()
    {
        var (svc, repo, runtime, clock) = Retry();
        var done = Pending("done", clock, DeploymentRepository.StatusStopped);
        done.DeleteConfirmedAt = clock.GetUtcNow();
        repo.Seed(done);
        repo.Seed(Row("active", DeploymentRepository.StatusRunning));

        await svc.RunOnceAsync(default);

        Assert.Empty(runtime.StopCalls);
    }

    [Fact]
    public async Task A_failed_start_keeps_its_failed_status_when_its_cleanup_is_confirmed()
    {
        var (svc, repo, runtime, clock) = Retry();
        repo.Seed(Pending("f1", clock, DeploymentRepository.StatusFailed));

        await svc.RunOnceAsync(default);

        Assert.Equal(DeploymentRepository.StatusFailed, repo.Find("f1")!.Status);
        Assert.NotNull(repo.Find("f1")!.DeleteConfirmedAt);
    }

    [Fact]
    public async Task Rows_stopped_before_confirmations_existed_are_retried_once_and_then_left_alone()
    {
        var (svc, repo, runtime, clock) = Retry();
        var legacy = Row("legacy", DeploymentRepository.StatusStopped);
        legacy.StoppedAt = clock.GetUtcNow().AddDays(-30);                      // StoppedAt set, no DeleteConfirmedAt: the old code never asked
        repo.Seed(legacy);

        await svc.RunOnceAsync(default);
        await svc.RunOnceAsync(default);

        Assert.Equal(["legacy"], runtime.StopCalls);
        Assert.NotNull(repo.Find("legacy")!.DeleteConfirmedAt);
    }

    [Fact]
    public async Task A_database_failure_in_a_pass_is_survived_and_the_next_pass_continues()
    {
        var (svc, repo, runtime, clock) = Retry();
        repo.Seed(Pending("d1", clock));
        var fail = true;
        repo.OnWrite = op => { if (fail && op == "confirm-deletion") throw new InvalidOperationException("db down"); };

        Assert.Equal(0, await svc.RunOnceAsync(default));                       // asked, confirmed by the runtime, but the row could not be marked
        fail = false;
        Assert.Equal(1, await svc.RunOnceAsync(default));                       // the retry is idempotent on both sides

        Assert.NotNull(repo.Find("d1")!.DeleteConfirmedAt);
    }

    [Fact]
    public async Task A_deployment_that_a_user_deleted_while_it_was_starting_is_removed_by_the_retry_loop_even_if_the_start_finished_later()
    {
        // The delete arrived while the start was still pulling: the Runtime Manager cancelled the start (the delete call returned a non-answer to the user = 202),
        // so the intent is in the database and the retry loop completes it.
        await using var app = DeployApp.Start();
        Seed(app, DeploymentRepository.StatusStarting);
        app.Runtime.StopFailures.Enqueue(new RuntimeException("Runtime Manager stop request timed out after 60 s"));
        Assert.Equal(HttpStatusCode.Accepted, (await DeleteAsync(app)).StatusCode);

        var (svc, _, _, _) = Retry(app.Repo, app.Runtime, app.Clock);
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        await svc.RunOnceAsync(default);

        Assert.NotNull(app.Repo.Find(Id)!.DeleteConfirmedAt);
        Assert.Equal(2, app.Runtime.StopCalls.Count);
    }
}
