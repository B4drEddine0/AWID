using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>
/// <c>POST /api/deploy/deployments/{id}/restart</c>: the update machinery with nothing to change. The same lock on the row (so a restart and an update, or two restarts, take turns),
/// the same refusals, the same rollback to the previous container when the new one cannot start, the same answer, and a configuration that is the row's own AT THE TIME the restart
/// begins - a restart can never put back an older configuration over an update that finished in the meantime.
/// </summary>
public sealed class DeployRestartTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private static string Image(char digest) => $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app@sha256:{new string(digest, 64)}";

    private static Task<HttpResponseMessage> RestartAsync(DeployApp app, string id = Id, Guid? user = null) =>
        app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{id}/restart", user: user));

    private static Deployment Seed(DeployApp app, string status = DeploymentRepository.StatusRunning, string? stored = null, Action<Deployment>? tweak = null)
    {
        var row = Row(Id, status);
        row.Port = 8080; row.MemoryMb = 256; row.CpuCores = 0.25; row.DiskMb = 512; row.HealthCheckPath = "/health";
        row.EnvVarsJson = stored ?? TestEnvironment.Stored(TestEnvironment.Shared, ("MODE", "prod"), ("TOKEN", "restart-secret"));
        tweak?.Invoke(row);
        app.Repo.Seed(row);
        return row;
    }

    private static StartResponse Applied(StartRequest r) => new()
    {
        DeploymentId = r.DeploymentId, ContainerId = "n1", PublicUrl = $"https://{r.DeploymentName}.awid.tech",
        AppliedMemoryMb = r.MemoryMb, AppliedCpuCores = r.CpuCores, AppliedDiskMb = r.DiskMb, AppliedPidsLimit = r.PidsLimit,
    };

    private static RuntimeException Failure(HttpStatusCode status, bool rolledBack) =>
        new($"Runtime Manager rejected replace request ({status})", status, "the container did not start") { RolledBack = rolledBack };

    // ---- success ------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(DeploymentRepository.StatusRunning)]
    [InlineData(DeploymentRepository.StatusStarting)]
    [InlineData(DeploymentRepository.StatusFailed)]
    public async Task A_restart_replaces_the_container_with_a_new_one_from_exactly_the_same_configuration_whatever_state_the_old_one_is_in(string status)
    {
        await using var app = DeployApp.Start();
        var stored = TestEnvironment.Stored(TestEnvironment.Shared, ("MODE", "prod"), ("TOKEN", "restart-secret"));
        var row = Seed(app, status, stored);
        var imageBefore = row.ImageRef;

        var response = await RestartAsync(app);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal((Id, "test-app", "https://test-app.awid.tech", "starting"),
            (body.GetProperty("deploymentId").GetString(), body.GetProperty("name").GetString(), body.GetProperty("publicUrl").GetString(), body.GetProperty("status").GetString()));
        Assert.Equal(["MODE", "TOKEN"], body.GetProperty("envVarNames").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain("restart-secret", body.ToString());

        var call = Assert.Single(app.Runtime.ReplaceCalls);
        Assert.Equal((Id, "test-app", DeployApp.UserId.ToString("D"), imageBefore, 8080, 256, "/health"), (call.DeploymentId, call.DeploymentName, call.OwnerId, call.ImageRef, call.Port, call.MemoryMb, call.HealthCheckPath));
        Assert.Equal(new Dictionary<string, string> { ["MODE"] = "prod", ["TOKEN"] = "restart-secret" }, call.EnvVars);   // the environment is opened only to start the container
        Assert.Empty(app.Runtime.StartCalls);                                                  // never a second deployment
        Assert.Empty(app.Runtime.StopCalls);                                                   // never a teardown

        Assert.Equal((imageBefore, stored, DeploymentRepository.StatusStarting, 1), (row.ImageRef, row.EnvVarsJson, row.Status, row.Revision));   // the stored configuration is unchanged, byte for byte
        Assert.Null(row.UpdateStartedAt);
        Assert.Null(row.PreviousConfigJson);                                                   // the saved copy is dropped once the restart succeeded
        Assert.NotNull(row.UpdatedAt);                                                         // so a client that lost the answer can tell that it took effect
        Assert.Null(row.StoppedAt);
        Assert.Single(app.Repo.All);
    }

    [Fact]
    public async Task A_restart_picks_up_the_configuration_the_row_has_when_it_begins_never_an_older_one_read_before()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        // Another request (an update) commits between the moment the handler reads the row and the moment the restart begins: the begin must see THAT configuration.
        app.Repo.OnWrite = op =>
        {
            if (op != "begin-update") return;
            app.Repo.OnWrite = null;
            row.ImageRef = Image('c');
            row.Port = 7070;
            row.EnvVarsJson = TestEnvironment.Stored(TestEnvironment.Shared, ("MODE", "from-the-update"));
        };

        Assert.Equal(HttpStatusCode.OK, (await RestartAsync(app)).StatusCode);

        var call = Assert.Single(app.Runtime.ReplaceCalls);
        Assert.Equal((Image('c'), 7070, "from-the-update"), (call.ImageRef, call.Port, call.EnvVars["MODE"]));
        Assert.Equal((Image('c'), 7070), (row.ImageRef, row.Port));
    }

    // ---- who may, and when ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Somebody_elses_deployment_and_an_unknown_one_are_both_not_found_and_nothing_is_replaced()
    {
        await using var app = DeployApp.Start();
        var theirs = Seed(app, tweak: r => r.UserId = Guid.Parse("33333333-3333-3333-3333-333333333333"));

        Assert.Equal(HttpStatusCode.NotFound, (await RestartAsync(app)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await RestartAsync(app, "ffffffffffffffffffffffffffffffff")).StatusCode);

        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Equal((0, null), (theirs.Revision, theirs.UpdateStartedAt));
    }

    [Fact]
    public async Task A_restart_needs_the_service_token_and_a_user_identity_and_a_verified_email()
    {
        await using var app = DeployApp.Start();
        Seed(app);

        using var noToken = app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/restart");
        noToken.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-the-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Client.SendAsync(noToken)).StatusCode);

        using var noIdentity = new HttpRequestMessage(HttpMethod.Post, $"/api/deploy/deployments/{Id}/restart");
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Client.SendAsync(noIdentity)).StatusCode);

        using var unverified = app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/restart");
        unverified.Headers.Remove("X-Awid-Email-Verified");
        unverified.Headers.Add("X-Awid-Email-Verified", "false");
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Client.SendAsync(unverified)).StatusCode);

        Assert.Empty(app.Runtime.ReplaceCalls);
    }

    [Fact]
    public async Task A_restart_is_refused_without_recording_anything_when_the_runtime_manager_is_unavailable()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        app.Runtime.Available = false;

        var response = await RestartAsync(app);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("Your deployment was not changed", await response.Content.ReadAsStringAsync());
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Equal((0, null, DeploymentRepository.StatusRunning), (row.Revision, row.UpdateStartedAt, row.Status));
    }

    [Fact]
    public async Task A_deployment_that_is_deleted_or_still_being_created_or_already_changing_is_refused_with_a_409_and_nothing_is_replaced()
    {
        await using var app = DeployApp.Start();
        var deleted = Seed(app, tweak: r => { r.StoppedAt = DateTimeOffset.UtcNow; r.Status = DeploymentRepository.StatusDeleting; });
        Assert.Equal(HttpStatusCode.Conflict, (await RestartAsync(app)).StatusCode);
        Assert.Contains("deleted", await (await RestartAsync(app)).Content.ReadAsStringAsync());

        await using var creating = DeployApp.Start();
        Seed(creating, tweak: r => r.CreationCompletedAt = null);
        Assert.Equal(HttpStatusCode.Conflict, (await RestartAsync(creating)).StatusCode);

        await using var busy = DeployApp.Start();
        Seed(busy, DeploymentRepository.StatusUpdating, tweak: r => { r.UpdateStartedAt = DateTimeOffset.UtcNow; r.Revision = 3; });
        var response = await RestartAsync(busy);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("Another update or restart", await response.Content.ReadAsStringAsync());

        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Empty(creating.Runtime.ReplaceCalls);
        Assert.Empty(busy.Runtime.ReplaceCalls);
        Assert.Null(deleted.UpdateStartedAt);
    }

    // ---- failure ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_restart_whose_new_container_cannot_start_leaves_the_previous_configuration_and_says_the_previous_container_was_restored()
    {
        await using var app = DeployApp.Start();
        var stored = TestEnvironment.Stored(TestEnvironment.Shared, ("MODE", "prod"));
        var row = Seed(app, stored: stored);
        app.Runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));
        app.Runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(Failure(HttpStatusCode.InternalServerError, rolledBack: true));

        var response = await RestartAsync(app);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("Restart failed", text);                                                // the wording is the restart's, not the update's
        Assert.Contains("Your previous version was restored and is running.", text);
        Assert.Equal((stored, Image('a'), DeploymentRepository.StatusRunning), (row.EnvVarsJson, row.ImageRef, row.Status));
        Assert.Null(row.UpdateStartedAt);
        Assert.Null(row.PreviousConfigJson);
        Assert.Null(row.UpdatedAt);                                                             // a failed restart is not "updated"
        Assert.Null(row.StoppedAt);                                                             // and it never deletes the deployment
        Assert.Empty(app.Runtime.StopCalls);
    }

    [Fact]
    public async Task A_restart_cannot_be_started_when_the_stored_environment_cannot_be_opened_the_running_container_is_left_alone()
    {
        await using var app = DeployApp.Start();
        var lost = TestEnvironment.NewProtector().Protect(new Dictionary<string, string> { ["MODE"] = "prod" });
        var row = Seed(app, stored: lost);

        var response = await RestartAsync(app);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("Environment unavailable", await response.Content.ReadAsStringAsync());
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Equal((0, null, lost), (row.Revision, row.UpdateStartedAt, row.EnvVarsJson));
    }

    // ---- concurrency --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_restarts_at_once_take_turns_exactly_one_runs_and_the_other_is_refused()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Runtime.ReplaceBehavior = async (request, _) => { started.TrySetResult(); await release.Task; return Applied(request); };

        var first = RestartAsync(app);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = await RestartAsync(app);

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        release.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        Assert.Single(app.Runtime.ReplaceCalls);
        Assert.Equal(1, app.Repo.Find(Id)!.Revision);
    }

    [Fact]
    public async Task An_update_sent_while_a_restart_is_running_is_refused_and_changes_nothing()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Runtime.ReplaceBehavior = async (request, _) => { started.TrySetResult(); await release.Task; return Applied(request); };

        var restart = RestartAsync(app);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var update = await app.Client.SendAsync(app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}",
            new { name = "test-app", imageRef = Image('b'), port = 9090, memoryMb = 384, cpuCores = 0.5, diskMb = 1024, healthCheckPath = "/ready" }));

        Assert.Equal(HttpStatusCode.Conflict, update.StatusCode);
        release.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await restart).StatusCode);
        Assert.Equal((Image('a'), 8080, 1), (row.ImageRef, row.Port, row.Revision));            // the restart's configuration, untouched by the refused update
        Assert.Single(app.Runtime.ReplaceCalls);
    }

    [Fact]
    public async Task A_caller_that_goes_away_does_not_interrupt_a_restart_it_still_ends_completed()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Runtime.ReplaceBehavior = async (request, _) => { started.TrySetResult(); await release.Task; return Applied(request); };
        using var gaveUp = new CancellationTokenSource();

        var restart = RestartAsync(app, ct: gaveUp.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        gaveUp.Cancel();                                                                        // the proxy's 30-second wait is over; the Deploy API goes on
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restart);
        release.SetResult();

        for (var i = 0; i < 500 && (row.UpdateStartedAt is not null || row.UpdatedAt is null); i++) await Task.Delay(20);
        Assert.Equal((null, DeploymentRepository.StatusStarting), (row.UpdateStartedAt, row.Status));
        Assert.NotNull(row.UpdatedAt);
        Assert.Null(row.StoppedAt);
    }

    private static Task<HttpResponseMessage> RestartAsync(DeployApp app, CancellationToken ct) =>
        app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/restart"), ct);
}
