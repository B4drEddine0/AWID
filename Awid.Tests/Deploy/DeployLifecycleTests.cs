using System.Net;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.Extensions.DependencyInjection;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>
/// Stop and Start WITHOUT deletion (<c>POST /api/deploy/deployments/{id}/stop|start</c>, <see cref="DeploymentLifecycle"/>): every transition, the refusals, failed and unconfirmed
/// operations, concurrency with each other and with updates, recovery by the reconciliation, and the activity history. The destructive Runtime delete is never used by a stop.
/// </summary>
public sealed class DeployLifecycleTests
{
    private const string Id = "b1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private static readonly Guid Other = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static Deployment Seed(DeployApp app, string status = DeploymentRepository.StatusRunning, Action<Deployment>? tweak = null)
    {
        var row = Row(Id, status);
        row.EnvVarsJson = TestEnvironment.Stored(TestEnvironment.Shared, ("MODE", "prod"), ("TOKEN", "lifecycle-secret"));
        tweak?.Invoke(row);
        app.Repo.Seed(row);
        return row;
    }

    private static Task<HttpResponseMessage> PostAsync(DeployApp app, string action, Guid? user = null) =>
        app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/{action}", user: user));

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static Deployment RowOf(DeployApp app) => app.Repo.All.Single(d => d.DeploymentId == Id);

    private static string[] EventTypes(DeployApp app) => [.. app.Events.All.Where(e => e.DeploymentId == Id).Select(e => e.Type)];

    // ---- running -> stopped -> running ----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_stop_keeps_the_deployment_its_configuration_and_its_environment_and_never_uses_the_runtime_delete()
    {
        await using var app = DeployApp.Start();
        var before = Seed(app);

        var response = await PostAsync(app, "stop");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);
        Assert.Equal("stopped", body.GetProperty("status").GetString());
        Assert.Equal("owner", body.GetProperty("stoppedBy").GetString());
        Assert.Equal([Id], app.Runtime.SuspendCalls);
        Assert.Empty(app.Runtime.StopCalls);                                    // the destructive delete was never asked for

        var row = RowOf(app);
        Assert.Null(row.StoppedAt);                                             // not deleted: it keeps its slot, name and URL
        Assert.NotNull(row.StopRequestedAt);
        Assert.Equal((before.Name, before.ImageRef, before.PublicUrl, before.EnvVarsJson), (row.Name, row.ImageRef, row.PublicUrl, row.EnvVarsJson));
        Assert.Equal(["stop_requested", "stopped"], EventTypes(app));
        Assert.DoesNotContain("lifecycle-secret", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_start_runs_the_saved_configuration_with_its_environment_and_the_deployment_is_meant_to_run_again()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        await PostAsync(app, "stop");

        var response = await PostAsync(app, "start");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("starting", (await JsonAsync(response)).GetProperty("status").GetString());
        var request = Assert.Single(app.Runtime.StartCalls);
        Assert.Equal((Id, "test-app"), (request.DeploymentId, request.DeploymentName));
        Assert.Equal("lifecycle-secret", request.EnvVars["TOKEN"]);
        var row = RowOf(app);
        Assert.Null(row.StopRequestedAt);
        Assert.Null(row.StartRequestedAt);
        Assert.Null(row.StoppedBy);
        Assert.Equal(app.Clock.GetUtcNow(), row.LastUsageReportedAt);         // the stopped time is not usage
        Assert.Equal(["stop_requested", "stopped", "start_requested", "started"], EventTypes(app));
    }

    [Fact]
    public async Task Stopping_twice_is_harmless_and_starting_what_runs_is_refused()
    {
        await using var app = DeployApp.Start();
        Seed(app);

        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(app, "start")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(app, "stop")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(app, "stop")).StatusCode);
        Assert.Single(app.Runtime.SuspendCalls);
        Assert.Empty(app.Runtime.StartCalls);
    }

    // ---- failures ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_unconfirmed_stop_is_202_stays_stopping_and_the_reconciliation_completes_it()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Runtime.SuspendBehavior = (_, _) => throw new RuntimeException("Runtime Manager suspend request timed out after 30 s");

        var response = await PostAsync(app, "stop");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("stopping", RowOf(app).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(app, "start")).StatusCode);              // still stopping: it cannot be started yet
        Assert.Equal(HttpStatusCode.Conflict, (await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/restart"))).StatusCode);

        app.Runtime.SuspendBehavior = null;
        await using (var scope = app.App.Services.CreateAsyncScope())
            Assert.Equal("stop completed", await scope.ServiceProvider.GetRequiredService<DeploymentLifecycle>().ReconcileAsync(RowOf(app), default));

        Assert.Equal("stopped", RowOf(app).Status);
        Assert.Contains("stop_failed", EventTypes(app));
        Assert.Equal("stopped", EventTypes(app)[^1]);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, 502, "could not be pulled")]
    [InlineData(HttpStatusCode.ServiceUnavailable, 503, "no room")]
    [InlineData(HttpStatusCode.UnprocessableEntity, 422, "image was refused")]
    public async Task A_failed_start_leaves_the_deployment_stopped_and_failed_with_a_reason_the_owner_can_act_on_and_it_can_be_started_again(HttpStatusCode runtimeStatus, int expected, string hint)
    {
        await using var app = DeployApp.Start();
        Seed(app);
        await PostAsync(app, "stop");
        app.Runtime.StartBehavior = (_, _) => throw new RuntimeException("rejected", runtimeStatus, "detail from runtime");

        var response = await PostAsync(app, "start");

        Assert.Equal(expected, (int)response.StatusCode);
        Assert.Contains(hint, await response.Content.ReadAsStringAsync());
        var row = RowOf(app);
        Assert.NotNull(row.StopRequestedAt);                                     // still stopped
        Assert.Null(row.StartRequestedAt);
        Assert.Equal("failed", row.Status);
        Assert.Contains(hint, row.LastError);
        Assert.Single(app.Runtime.SuspendCalls);                                // a refusal left nothing behind: no clean-up stop needed

        app.Runtime.StartBehavior = null;
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(app, "start")).StatusCode);
        Assert.Null(RowOf(app).StopRequestedAt);
    }

    [Fact]
    public async Task A_start_without_an_answer_is_stopped_again_so_nothing_runs_behind_a_stopped_record()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        await PostAsync(app, "stop");
        app.Runtime.StartBehavior = (_, _) => throw new RuntimeException("Runtime Manager start request timed out after 300 s");

        Assert.Equal(HttpStatusCode.InternalServerError, (await PostAsync(app, "start")).StatusCode);
        Assert.Equal(2, app.Runtime.SuspendCalls.Count);                         // the stop, then the clean-up of whatever the start may still create
        Assert.Equal("failed", RowOf(app).Status);
        Assert.NotNull(RowOf(app).StopRequestedAt);
    }

    // ---- refusals and isolation -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Update_restart_and_environment_changes_of_a_stopped_deployment_are_refused_and_change_nothing()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        await PostAsync(app, "stop");

        var update = await app.Client.SendAsync(app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}", DeployApp.ValidBody("test-app")));
        var restart = await PostAsync(app, "restart");
        var env = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/env", new { set = new[] { new { name = "A", value = "1" } } }));

        Assert.Equal(HttpStatusCode.Conflict, update.StatusCode);
        Assert.Contains("stopped", await update.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, restart.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, env.StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Equal("stopped", RowOf(app).Status);
    }

    [Fact]
    public async Task Another_users_deployment_is_404_for_stop_start_and_history()
    {
        await using var app = DeployApp.Start();
        Seed(app);

        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(app, "stop", Other)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(app, "start", Other)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}/events", user: Other))).StatusCode);
        Assert.Empty(app.Runtime.SuspendCalls);
    }

    [Fact]
    public async Task A_deployment_still_being_created_or_already_deleted_cannot_be_stopped()
    {
        await using var app = DeployApp.Start();
        Seed(app, DeploymentRepository.StatusStarting, r => r.CreationCompletedAt = null);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(app, "stop")).StatusCode);

        await using var deleted = DeployApp.Start();
        Seed(deleted, tweak: r => r.StoppedAt = DateTimeOffset.UtcNow);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(deleted, "stop")).StatusCode);
        Assert.Empty(app.Runtime.SuspendCalls);
        Assert.Empty(deleted.Runtime.SuspendCalls);
    }

    [Fact]
    public async Task An_owner_cannot_start_what_an_administrator_stopped_but_the_administrator_can()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        Assert.Equal(HttpStatusCode.OK, (await AdminAsync(app, HttpMethod.Post, $"deployments/{Id}/stop")).StatusCode);
        Assert.Equal("admin", RowOf(app).StoppedBy);

        var owner = await PostAsync(app, "start");
        Assert.Equal(HttpStatusCode.Forbidden, owner.StatusCode);
        Assert.Contains("administrator", await owner.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, (await AdminAsync(app, HttpMethod.Post, $"deployments/{Id}/start")).StatusCode);
        Assert.Null(RowOf(app).StopRequestedAt);
        Assert.Contains(app.Events.All, e => e.Type == "stop_requested" && e.Actor == "admin");
    }

    [Fact]
    public async Task A_stopped_deployment_can_be_deleted_with_the_real_delete()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        await PostAsync(app, "stop");

        var delete = await app.Client.SendAsync(app.Request(HttpMethod.Delete, $"/api/deploy/deployments/{Id}"));

        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Equal([Id], app.Runtime.StopCalls);
        Assert.NotNull(RowOf(app).StoppedAt);
        Assert.Equal("deleted", EventTypes(app)[^1]);
    }

    // ---- concurrency ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_simultaneous_stops_ask_the_runtime_once_and_a_restart_during_a_stop_is_refused()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        var release = new TaskCompletionSource();
        app.Runtime.SuspendBehavior = async (_, _) => await release.Task;

        var first = PostAsync(app, "stop");
        await WaitUntilAsync(() => app.Runtime.SuspendCalls.Count == 1);
        var second = await PostAsync(app, "stop");
        var restart = await PostAsync(app, "restart");
        var start = await PostAsync(app, "start");
        release.SetResult();

        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, restart.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, start.StatusCode);
        Assert.Single(app.Runtime.SuspendCalls);
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Equal("stopped", RowOf(app).Status);
    }

    [Fact]
    public async Task A_stop_during_an_update_is_refused()
    {
        await using var app = DeployApp.Start();
        Seed(app, tweak: r => { r.UpdateStartedAt = DateTimeOffset.UtcNow; r.Status = DeploymentRepository.StatusUpdating; });

        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(app, "stop")).StatusCode);
        Assert.Empty(app.Runtime.SuspendCalls);
    }

    // ---- reconciliation -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_reconciliation_neither_recovers_nor_deletes_a_stopped_deployment_and_stops_what_the_runtime_still_holds()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        await PostAsync(app, "stop");
        var reconciliation = new ReconciliationService(app.App.Services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Options.Options.Create(app.Options), app.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ReconciliationService>.Instance);

        await reconciliation.ReconcileAsync(default);                           // the Runtime Manager holds nothing for it: that is what "stopped" means
        Assert.Null(RowOf(app).StoppedAt);
        Assert.Empty(app.Runtime.StartCalls);
        Assert.Equal("stopped", RowOf(app).Status);

        app.Runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running)); // a start that finished late
        await reconciliation.ReconcileAsync(default);
        Assert.Equal(2, app.Runtime.SuspendCalls.Count);
        Assert.Empty(app.Runtime.StartCalls);
    }

    [Fact]
    public async Task An_interrupted_start_is_resolved_by_the_reconciliation()
    {
        await using var app = DeployApp.Start();
        Seed(app, DeploymentRepository.StatusStarting, r => { r.StopRequestedAt = app.Clock.GetUtcNow().AddHours(-1); r.StartRequestedAt = app.Clock.GetUtcNow().AddHours(-1); });
        await using var scope = app.App.Services.CreateAsyncScope();
        var lifecycle = scope.ServiceProvider.GetRequiredService<DeploymentLifecycle>();

        Assert.Equal("start failed", await lifecycle.ReconcileAsync(RowOf(app), default));   // the Runtime Manager does not hold it
        Assert.Equal(("failed", true), (RowOf(app).Status, RowOf(app).StopRequestedAt is not null));

        await using var running = DeployApp.Start();
        Seed(running, DeploymentRepository.StatusStarting, r => { r.StopRequestedAt = running.Clock.GetUtcNow().AddHours(-1); r.StartRequestedAt = running.Clock.GetUtcNow().AddHours(-1); });
        running.Runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));
        await using var scope2 = running.App.Services.CreateAsyncScope();
        Assert.Equal("start completed", await scope2.ServiceProvider.GetRequiredService<DeploymentLifecycle>().ReconcileAsync(RowOf(running), default));
        Assert.Null(RowOf(running).StopRequestedAt);
    }

    // ---- history and notifications ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_owner_sees_the_timeline_of_a_deployment_and_only_notable_events_as_notifications()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        await PostAsync(app, "stop");
        await PostAsync(app, "start");

        var timeline = await JsonAsync(await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}/events")));
        Assert.Equal(["started", "start_requested", "stopped", "stop_requested"], timeline.EnumerateArray().Select(e => e.GetProperty("type").GetString()));

        var notifications = await JsonAsync(await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/deploy/events")));
        Assert.Equal(["started", "stopped"], notifications.EnumerateArray().Select(e => e.GetProperty("type").GetString()));
        var last = notifications[0].GetProperty("id").GetInt64();
        Assert.Empty((await JsonAsync(await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/events?after={last}")))).EnumerateArray());

        Assert.Empty((await JsonAsync(await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/deploy/events", user: Other)))).EnumerateArray());
    }

    // ---- administration ----------------------------------------------------------------------------------------------------------------

    private static Task<HttpResponseMessage> AdminAsync(DeployApp app, HttpMethod method, string path, string? marker = AdminEndpoints.Marker)
    {
        var request = new HttpRequestMessage(method, $"/api/operator/admin/{path}");
        if (marker is not null) request.Headers.Add("X-Awid-Operator", marker);
        request.Headers.Add("X-Awid-Admin-Id", Guid.NewGuid().ToString());
        return app.Client.SendAsync(request);
    }

    [Fact]
    public async Task The_admin_endpoints_need_the_marker_and_never_return_an_environment_value()
    {
        await using var app = DeployApp.Start();
        Seed(app);

        Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(app, HttpMethod.Get, "deployments", marker: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(app, HttpMethod.Get, "deployments", marker: "takedown")).StatusCode);
        var withoutToken = new HttpRequestMessage(HttpMethod.Get, "/api/operator/admin/deployments");
        withoutToken.Headers.Add("X-Awid-Operator", "admin");
        using var anonymous = new HttpClient { BaseAddress = app.Client.BaseAddress };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(withoutToken)).StatusCode);

        var list = await AdminAsync(app, HttpMethod.Get, "deployments");
        var text = await list.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.DoesNotContain("lifecycle-secret", text);
        Assert.DoesNotContain("TOKEN", text);                                     // not even the names: only a count
        var item = JsonDocument.Parse(text).RootElement.GetProperty("items")[0];
        Assert.Equal(2, item.GetProperty("envVarCount").GetInt32());

        var detail = await AdminAsync(app, HttpMethod.Get, $"deployments/{Id}");
        Assert.DoesNotContain("lifecycle-secret", await detail.Content.ReadAsStringAsync());

        var stats = await JsonAsync(await AdminAsync(app, HttpMethod.Get, "stats"));
        Assert.Equal(1, stats.GetProperty("total").GetInt32());
        Assert.Equal(256, stats.GetProperty("allocated").GetProperty("memoryMb").GetInt32());
    }

    [Fact]
    public async Task The_admin_search_filters_by_state_and_text()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        var other = Row("c1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4", user: Other);
        other.Name = "shop-api";
        other.StopRequestedAt = DateTimeOffset.UtcNow; other.Status = DeploymentRepository.StatusStopped;
        app.Repo.Seed(other);

        static IEnumerable<string?> Names(JsonElement e) => e.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString());
        Assert.Equal(["shop-api"], Names(await JsonAsync(await AdminAsync(app, HttpMethod.Get, "deployments?state=stopped"))));
        Assert.Equal(["test-app"], Names(await JsonAsync(await AdminAsync(app, HttpMethod.Get, "deployments?state=running"))));
        Assert.Equal(["shop-api"], Names(await JsonAsync(await AdminAsync(app, HttpMethod.Get, "deployments?q=SHOP"))));
        Assert.Equal(["shop-api"], Names(await JsonAsync(await AdminAsync(app, HttpMethod.Get, $"deployments?userId={Other}"))));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not reached");
            await Task.Delay(10);
        }
    }
}
