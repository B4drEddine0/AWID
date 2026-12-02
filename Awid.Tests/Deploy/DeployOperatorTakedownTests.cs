using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>
/// <c>DELETE /api/operator/deployments/{idOrName}</c> on the Deploy API: the operator's takedown, reachable only with the Gateway's service token AND the marker header only the
/// Gateway's operator endpoint sets. It is the user's own delete with the same durable mechanism, for anybody's deployment: the intent is recorded first (so nothing can bring the
/// deployment back), the Runtime Manager is asked to remove it, and "removed" is answered only when the Runtime Manager confirmed it AND no longer holds it.
/// </summary>
public sealed class DeployOperatorTakedownTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private static readonly Guid Owner = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static HttpRequestMessage Takedown(string idOrName, string? marker = "takedown")
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/operator/deployments/{idOrName}");
        if (marker is not null) request.Headers.Add("X-Awid-Operator", marker);
        return request;
    }

    private static Deployment Seed(DeployApp app, string id = Id, string name = "victim-app", Guid? owner = null, Action<Deployment>? tweak = null)
    {
        var row = Row(id, user: owner ?? Owner);
        row.Name = name;
        tweak?.Invoke(row);
        app.Repo.Seed(row);
        return row;
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    // ---- it takes the deployment down ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_takedown_by_id_stops_and_removes_the_deployment_of_any_owner_and_says_who_and_what()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        var response = await app.Client.SendAsync(Takedown(Id));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonOf(response);
        Assert.Equal((Id, "victim-app", Owner.ToString(), "removed"), (body.GetProperty("deploymentId").GetString(), body.GetProperty("name").GetString(), body.GetProperty("userId").GetString(), body.GetProperty("status").GetString()));
        Assert.Equal([Id], app.Runtime.StopCalls);                                              // the Runtime Manager was really asked: the row is not merely marked
        Assert.NotNull(row.StoppedAt);                                                          // no longer wanted ...
        Assert.NotNull(row.DeleteConfirmedAt);                                                  // ... and the removal confirmed
        Assert.Equal(DeploymentRepository.StatusStopped, row.Status);
        Assert.Empty(await app.Repo.GetForUserAsync(Owner, default));                           // it no longer counts against the owner
    }

    [Fact]
    public async Task A_takedown_by_the_name_of_an_active_deployment_works_and_ignores_deleted_ones_of_the_same_name()
    {
        await using var app = DeployApp.Start();
        Seed(app, "b1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4", tweak: r => { r.StoppedAt = DateTimeOffset.UtcNow; r.DeleteConfirmedAt = DateTimeOffset.UtcNow; r.Status = DeploymentRepository.StatusStopped; });   // an old, deleted one
        var live = Seed(app);

        var response = await app.Client.SendAsync(Takedown("victim-app"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Id, (await JsonOf(response)).GetProperty("deploymentId").GetString());
        Assert.Equal([Id], app.Runtime.StopCalls);
        Assert.NotNull(live.DeleteConfirmedAt);
    }

    [Fact]
    public async Task An_ambiguous_name_is_refused_with_the_ids_and_nothing_is_taken_down()
    {
        await using var app = DeployApp.Start();
        var a = Seed(app, Id, "same-name", Owner);
        var b = Seed(app, "b1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4", "same-name", Guid.Parse("55555555-5555-5555-5555-555555555555"));

        var response = await app.Client.SendAsync(Takedown("same-name"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains(a.DeploymentId, text);
        Assert.Contains(b.DeploymentId, text);
        Assert.Empty(app.Runtime.StopCalls);
        Assert.Null(a.StoppedAt);
        Assert.Null(b.StoppedAt);
    }

    [Fact]
    public async Task An_unknown_deployment_is_a_404_and_a_malformed_target_is_a_400_and_neither_touches_anything()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        Assert.Equal(HttpStatusCode.NotFound, (await app.Client.SendAsync(Takedown("no-such-app"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Client.SendAsync(Takedown("Not_Valid"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Client.SendAsync(Takedown(new string('a', 65)))).StatusCode);

        Assert.Empty(app.Runtime.StopCalls);
        Assert.Null(row.StoppedAt);
    }

    // ---- who may call it -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Without_the_marker_header_the_takedown_is_forbidden_even_with_the_service_token_so_no_user_request_can_reach_it()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        Assert.Equal(HttpStatusCode.Forbidden, (await app.Client.SendAsync(Takedown(Id, marker: null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Client.SendAsync(Takedown(Id, marker: "delete"))).StatusCode);

        // A user's own identity headers do not make it a user route either: it is the same refusal.
        using var asUser = app.Request(HttpMethod.Delete, $"/api/operator/deployments/{Id}", user: Owner);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Client.SendAsync(asUser)).StatusCode);

        Assert.Empty(app.Runtime.StopCalls);
        Assert.Null(row.StoppedAt);
    }

    [Fact]
    public async Task Without_the_service_token_the_takedown_is_unauthorized_whatever_else_is_sent()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        using var request = Takedown(Id);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-the-token");

        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Client.SendAsync(request)).StatusCode);

        Assert.Empty(app.Runtime.StopCalls);
        Assert.Null(row.StoppedAt);
    }

    // ---- it is really stopped, and stays stopped ---------------------------------------------------------------------------------

    [Fact]
    public async Task When_the_runtime_manager_cannot_confirm_it_the_answer_is_202_deleting_the_intent_is_recorded_and_a_repeat_finishes_it()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        app.Runtime.StopFailures.Enqueue(new RuntimeException("Runtime Manager stop request timed out"));

        var first = await app.Client.SendAsync(Takedown(Id));

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal("deleting", (await JsonOf(first)).GetProperty("status").GetString());      // never "removed" when it is not known
        Assert.NotNull(row.StoppedAt);                                                          // recorded FIRST: it is no longer wanted, the retry loop finishes it
        Assert.Null(row.DeleteConfirmedAt);
        Assert.Contains(row, await app.Repo.GetPendingDeletionsAsync(10, default));

        var second = await app.Client.SendAsync(Takedown(Id));                                  // by id: the deployment is already being deleted

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("removed", (await JsonOf(second)).GetProperty("status").GetString());
        Assert.NotNull(row.DeleteConfirmedAt);
        Assert.Equal(2, app.Runtime.StopCalls.Count);
    }

    [Fact]
    public async Task When_the_runtime_manager_confirms_but_still_reports_the_deployment_the_answer_is_502_still_present_not_removed()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        app.Runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));

        var response = await app.Client.SendAsync(Takedown(Id));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("still_present", (await JsonOf(response)).GetProperty("status").GetString());
        Assert.NotNull(row.StoppedAt);                                                          // still not wanted: the orphan sweep removes what the Runtime Manager still holds
    }

    [Fact]
    public async Task A_deployment_that_was_taken_down_cannot_be_updated_or_restarted_back_to_life()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app, owner: DeployApp.UserId);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.SendAsync(Takedown(Id))).StatusCode);

        var update = await app.Client.SendAsync(app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}",
            new { name = "victim-app", imageRef = $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app@sha256:{new string('b', 64)}", port = 8080, memoryMb = 256, cpuCores = 0.25, diskMb = 512, healthCheckPath = "/health" }));
        var restart = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/restart"));

        Assert.Equal(HttpStatusCode.Conflict, update.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, restart.StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Empty(app.Runtime.StartCalls);
        Assert.NotNull(row.StoppedAt);
    }

    [Fact]
    public async Task A_takedown_during_an_update_wins_the_update_ends_as_deleted_and_the_teardown_is_asked_for_again()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app, owner: DeployApp.UserId);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Runtime.ReplaceBehavior = async (request, _) =>
        {
            started.TrySetResult();
            await release.Task;
            return new StartResponse { DeploymentId = request.DeploymentId, ContainerId = "n1", PublicUrl = "https://victim-app.awid.tech", AppliedMemoryMb = request.MemoryMb, AppliedCpuCores = request.CpuCores, AppliedDiskMb = request.DiskMb, AppliedPidsLimit = request.PidsLimit };
        };

        var update = app.Client.SendAsync(app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}",
            new { name = "victim-app", imageRef = $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app@sha256:{new string('b', 64)}", port = 8080, memoryMb = 256, cpuCores = 0.25, diskMb = 512, healthCheckPath = "/health" }));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var takedown = await app.Client.SendAsync(Takedown(Id));
        Assert.Equal(HttpStatusCode.OK, takedown.StatusCode);
        var stopsBefore = app.Runtime.StopCalls.Count;
        release.SetResult();
        var updateResponse = await update;

        Assert.Equal(HttpStatusCode.Conflict, updateResponse.StatusCode);
        Assert.Contains("deleted while it was being updated.", await updateResponse.Content.ReadAsStringAsync());   // not "updateed"
        Assert.NotNull(row.StoppedAt);
        Assert.Null(row.UpdatedAt);                                                             // the update did not complete over the delete
        Assert.True(app.Runtime.StopCalls.Count > stopsBefore, "what the update left was not removed again");
    }
}
