using System.Net;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>
/// <c>PUT /api/deploy/deployments/{id}</c> as the Gateway calls it (service token + trusted identity headers): the same validation and entitlement clamping as a creation, the user's own
/// deployment only, an immutable name, the revision-token transitions, and the Runtime Manager's rollback answers. A failed update never deletes the deployment or frees its slot;
/// an update the Deploy API died in the middle of is rolled back by the reconciliation, never deleted.
/// </summary>
public sealed class DeployUpdateTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private static readonly Guid Other = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static string Digest(char c) => new(c, 64);
    private static string Image(char digest, Guid? user = null) => $"{DeployApp.AcrHost}/{(user ?? DeployApp.UserId):D}/app@sha256:{Digest(digest)}";

    /// <summary>The body of an update: by default the deployment's own name and a NEW image (digest b; the seeded row has digest a).</summary>
    private static object Body(string? name = null, char digest = 'b', int? port = null, int? memoryMb = null, double? cpuCores = null, int? diskMb = null,
        string? healthCheckPath = null, string? imageRef = null, Dictionary<string, string>? env = null, Guid? user = null) => new
    {
        name = name ?? "test-app",
        imageRef = imageRef ?? Image(digest, user),
        port = port ?? 9090, memoryMb = memoryMb ?? 384, cpuCores = cpuCores ?? 0.5, diskMb = diskMb ?? 1024,
        healthCheckPath = healthCheckPath ?? "/ready",
        envVars = env ?? new Dictionary<string, string> { ["MODE"] = "new" },
    };

    private static Task<HttpResponseMessage> PutAsync(DeployApp app, string id = Id, object? body = null, Guid? user = null, CancellationToken ct = default) =>
        app.Client.SendAsync(app.Request(HttpMethod.Put, $"/api/deploy/deployments/{id}", body ?? Body(user: user), user), ct);

    private static Deployment Seed(DeployApp app, string status = DeploymentRepository.StatusRunning, Action<Deployment>? tweak = null)
    {
        var row = Row(Id, status);
        row.Port = 8080; row.MemoryMb = 256; row.CpuCores = 0.25; row.DiskMb = 512; row.HealthCheckPath = "/health"; row.EnvVarsJson = "{\"MODE\":\"old\"}";
        tweak?.Invoke(row);
        app.Repo.Seed(row);
        return row;
    }

    private static StartResponse Applied(StartRequest r, string container = "n1") => new()
    {
        DeploymentId = r.DeploymentId, ContainerId = container, PublicUrl = $"https://{r.DeploymentName}.awid.tech",
        AppliedMemoryMb = r.MemoryMb, AppliedCpuCores = r.CpuCores, AppliedDiskMb = r.DiskMb, AppliedPidsLimit = r.PidsLimit,
    };

    private static RuntimeException Failure(HttpStatusCode? status, bool? rolledBack, string detail = "the container did not start") =>
        new($"Runtime Manager rejected replace request ({status})", status, detail) { RolledBack = rolledBack };

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), "the condition was not reached in time");
    }

    /// <summary>The row is exactly what it was before an update was tried: the old configuration, no marker, no saved copy, still wanted.</summary>
    private static void AssertPrevious(Deployment row)
    {
        Assert.Equal(Image('a'), row.ImageRef);
        Assert.Equal((8080, 256, 0.25, 512, "/health", "{\"MODE\":\"old\"}"), (row.Port, row.MemoryMb, row.CpuCores, row.DiskMb, row.HealthCheckPath, row.EnvVarsJson));
        Assert.Null(row.UpdateStartedAt);
        Assert.Null(row.PreviousConfigJson);
        Assert.Null(row.StoppedAt);                                                            // an update never makes a deployment terminal ...
        Assert.Null(row.DeleteConfirmedAt);
    }

    private static void AssertNew(Deployment row)
    {
        Assert.Equal(Image('b'), row.ImageRef);
        // The stored environment is the protected form: it is opened to compare, and it is not the clear text.
        Assert.StartsWith("dp1:", row.EnvVarsJson);
        Assert.Equal((9090, 384, 0.5, 1024, "/ready", "new"), (row.Port, row.MemoryMb, row.CpuCores, row.DiskMb, row.HealthCheckPath, TestEnvironment.Shared.Unprotect(row.EnvVarsJson)["MODE"]));
    }

    // ---- success ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_update_replaces_the_container_of_the_same_deployment_and_keeps_its_id_name_and_url()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        var response = await PutAsync(app);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal((Id, "test-app", "https://test-app.awid.tech", "starting"),
            (body.GetProperty("deploymentId").GetString(), body.GetProperty("name").GetString(), body.GetProperty("publicUrl").GetString(), body.GetProperty("status").GetString()));

        var call = Assert.Single(app.Runtime.ReplaceCalls);
        Assert.Equal((Id, "test-app", DeployApp.UserId.ToString("D"), 128), (call.DeploymentId, call.DeploymentName, call.OwnerId, call.PidsLimit));
        Assert.Equal((Image('b'), 9090, 384, "/ready", "new"), (call.ImageRef, call.Port, call.MemoryMb, call.HealthCheckPath, call.EnvVars["MODE"]));
        Assert.Empty(app.Runtime.StartCalls);                                                  // never a second deployment
        Assert.Empty(app.Runtime.StopCalls);                                                   // never a teardown

        AssertNew(row);
        Assert.Equal(DeploymentRepository.StatusStarting, row.Status);
        Assert.Null(row.UpdateStartedAt);
        Assert.Null(row.PreviousConfigJson);                                                   // the saved copy is dropped once the update succeeded
        Assert.NotNull(row.UpdatedAt);
        Assert.Null(row.StoppedAt);
        Assert.Equal(1, row.Revision);
        Assert.Single(app.Repo.All);
    }

    [Fact]
    public async Task Updates_can_follow_each_other_and_each_gets_its_own_revision()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(app)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(app, body: Body(digest: 'c'))).StatusCode);

        Assert.Equal(Image('c'), row.ImageRef);
        Assert.Equal(2, row.Revision);
        Assert.Equal(2, app.Runtime.ReplaceCalls.Count);
    }

    [Fact]
    public async Task The_time_of_the_last_completed_update_is_shown_and_moves_only_when_an_update_succeeds()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        async Task<JsonElement> ReadAsync() => JsonDocument.Parse(await (await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}"))).Content.ReadAsStringAsync()).RootElement;
        async Task<JsonElement> ListedAsync() => JsonDocument.Parse(await (await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/deploy/deployments"))).Content.ReadAsStringAsync()).RootElement[0];

        Assert.Equal(JsonValueKind.Null, (await ReadAsync()).GetProperty("updatedAt").ValueKind);        // never updated

        // A failed update (rolled back) does not move it ...
        app.Runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(Failure(HttpStatusCode.BadGateway, rolledBack: true));
        await PutAsync(app);
        Assert.Equal(JsonValueKind.Null, (await ReadAsync()).GetProperty("updatedAt").ValueKind);

        // ... a successful one does, and says when, in the answer, the status and the list.
        app.Runtime.ReplaceBehavior = null;
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        var response = await PutAsync(app);
        var answered = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("updatedAt").GetDateTimeOffset();
        Assert.Equal(app.Repo.Find(Id)!.UpdatedAt, answered);
        Assert.Equal(answered, (await ReadAsync()).GetProperty("updatedAt").GetDateTimeOffset());
        Assert.Equal(answered, (await ListedAsync()).GetProperty("updatedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task The_configuration_is_shown_with_the_names_of_the_environment_variables_and_never_their_values()
    {
        await using var app = DeployApp.Start();
        Seed(app, tweak: r => r.EnvVarsJson = "{\"ZETA\":\"zeta-secret-value\",\"API_KEY\":\"api-secret-value\"}");

        var get = await (await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}"))).Content.ReadAsStringAsync();
        var list = await (await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/deploy/deployments"))).Content.ReadAsStringAsync();
        var put = await (await PutAsync(app, body: Body(env: new Dictionary<string, string> { ["NEW_KEY"] = "new-secret-value" }))).Content.ReadAsStringAsync();

        foreach (var text in new[] { get, list, put })
            foreach (var secret in new[] { "zeta-secret-value", "api-secret-value", "new-secret-value" })
                Assert.DoesNotContain(secret, text);                                                  // the values are secrets: never returned, by any endpoint

        var shown = JsonDocument.Parse(get).RootElement;
        Assert.Equal(["API_KEY", "ZETA"], shown.GetProperty("envVarNames").EnumerateArray().Select(e => e.GetString()).ToArray());   // sorted names
        Assert.Equal((Image('a'), 8080, 256, 0.25, 512, "/health"),
            (shown.GetProperty("imageRef").GetString(), shown.GetProperty("port").GetInt32(), shown.GetProperty("memoryMb").GetInt32(), shown.GetProperty("cpuCores").GetDouble(), shown.GetProperty("diskMb").GetInt32(), shown.GetProperty("healthCheckPath").GetString()));
        Assert.Equal("API_KEY", JsonDocument.Parse(list).RootElement[0].GetProperty("envVarNames")[0].GetString());

        var updated = JsonDocument.Parse(put).RootElement;                                            // after the update the answer shows what now runs
        Assert.Equal((Image('b'), 9090), (updated.GetProperty("imageRef").GetString(), updated.GetProperty("port").GetInt32()));
        Assert.Equal(["NEW_KEY"], updated.GetProperty("envVarNames").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    public async Task Limits_above_the_entitlement_are_refused_exactly_as_for_a_creation_and_the_deployment_is_not_touched()
    {
        await using var app = DeployApp.Start();   // entitlement: 1024 MB, 2 cores, 4096 MB disk
        var before = Seed(app);
        var limitsBefore = (before.MemoryMb, before.CpuCores, before.DiskMb, before.ImageRef);

        var response = await PutAsync(app, body: Body(memoryMb: 5000, cpuCores: 8, diskMb: 99999));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var detail = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("detail").GetString()!;
        Assert.Contains("Requested RAM: 5000 MB (maximum 1024 MB).", detail);
        Assert.EndsWith("Your deployment was not changed.", detail);
        Assert.Empty(app.Runtime.ReplaceCalls);
        var row = app.Repo.Find(Id)!;
        Assert.Equal(limitsBefore, (row.MemoryMb, row.CpuCores, row.DiskMb, row.ImageRef));
        Assert.Null(row.UpdateStartedAt);
    }

    [Fact]
    public async Task The_record_says_what_the_runtime_manager_verifiably_applied()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        app.Runtime.ReplaceBehavior = (req, _) => Task.FromResult(new StartResponse
        {
            DeploymentId = req.DeploymentId, ContainerId = "n1", PublicUrl = "https://test-app.awid.tech",
            AppliedMemoryMb = 128, AppliedCpuCores = 0.1, AppliedDiskMb = 256, AppliedPidsLimit = 64,   // the Runtime Manager's maxima are lower than requested
        });

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(app)).StatusCode);

        Assert.Equal((128, 0.1, 256), (row.MemoryMb, row.CpuCores, row.DiskMb));
        Assert.Null(row.UpdateStartedAt);
    }

    // ---- who may update, and what ----------------------------------------------------------------------------------------------------

    public static TheoryData<string, object> Invalid => new()
    {
        { "port 0", Body(port: 0) },
        { "port too high", Body(port: 70000) },
        { "memory below minimum", Body(memoryMb: 31) },
        { "cpu below minimum", Body(cpuCores: 0.01) },
        { "disk below minimum", Body(diskMb: 63) },
        { "health path without slash", Body(healthCheckPath: "ready") },
        { "invalid environment variable name", Body(env: new Dictionary<string, string> { ["1BAD"] = "x" }) },
        { "image on docker hub", Body(imageRef: "nginx@sha256:" + new string('a', 64)) },
        { "image with a tag", Body(imageRef: $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app:latest") },
        { "image from another registry", Body(imageRef: $"evil.azurecr.io/{DeployApp.UserId:D}/app@sha256:{new string('a', 64)}") },
        { "image in another users namespace", Body(imageRef: Image('b', Other)) },
        { "name that is not a name at all", Body(name: "My.App") },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task An_invalid_update_is_a_400_before_anything_is_recorded_or_sent(string why, object body)
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        var response = await PutAsync(app, body: body);

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{why}: got {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        Assert.Empty(app.Runtime.ReplaceCalls);
        AssertPrevious(row);
        Assert.Equal(0, row.Revision);                                                         // not even begun
        Assert.Equal(DeploymentRepository.StatusRunning, row.Status);
    }

    [Fact]
    public async Task The_name_of_a_deployment_cannot_be_changed()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        var response = await PutAsync(app, body: Body(name: "another-name"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Contains("cannot be changed", problem.GetProperty("errors").GetProperty("name")[0].GetString());
        Assert.Empty(app.Runtime.ReplaceCalls);
        AssertPrevious(row);
        Assert.Equal("test-app", row.Name);
        Assert.Equal("https://test-app.awid.tech", row.PublicUrl);
    }

    [Fact]
    public async Task Another_users_deployment_and_an_unknown_one_are_both_404_and_nothing_is_touched()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        var notMine = await PutAsync(app, body: Body(user: Other), user: Other);               // a valid request of a user who does not own it
        var unknown = await PutAsync(app, id: "ffffffffffffffffffffffffffffffff");

        Assert.Equal(HttpStatusCode.NotFound, notMine.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
        AssertPrevious(row);
        Assert.Equal(0, row.Revision);
    }

    [Fact]
    public async Task A_caller_without_the_service_token_or_the_identity_headers_gets_nothing()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        var noToken = app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}", Body());
        using var anonymous = new HttpClient { BaseAddress = app.Client.BaseAddress };
        var wrongToken = app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}", Body());
        wrongToken.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "not-the-token");
        var noIdentity = app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}", Body());
        noIdentity.Headers.Remove("X-Awid-User-Id");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(noToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(wrongToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Client.SendAsync(noIdentity)).StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
        AssertPrevious(row);
    }

    [Fact]
    public async Task A_user_whose_email_is_not_verified_cannot_update()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var request = app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}", Body());
        request.Headers.Remove("X-Awid-Email-Verified");
        request.Headers.Add("X-Awid-Email-Verified", "false");

        var response = await app.Client.SendAsync(request);

        Assert.True(response.StatusCode is HttpStatusCode.Forbidden, $"got {(int)response.StatusCode}");
        Assert.Empty(app.Runtime.ReplaceCalls);
        AssertPrevious(row);
    }

    // ---- which deployments can be updated -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("deleting")]
    [InlineData("deleted-and-confirmed")]
    public async Task A_deployment_that_is_deleted_or_being_deleted_cannot_be_updated(string how)
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        await app.Repo.RequestDeletionAsync(Id, DateTimeOffset.UtcNow, DeploymentRepository.StatusDeleting, null, default);
        if (how == "deleted-and-confirmed") await app.Repo.MarkDeleteConfirmedAsync(Id, DateTimeOffset.UtcNow, default);

        var response = await PutAsync(app);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Equal(Image('a'), row.ImageRef);
        Assert.Equal(0, row.Revision);
    }

    [Fact]
    public async Task A_deployment_whose_first_start_is_not_over_cannot_be_updated_yet()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app, DeploymentRepository.StatusStarting, r => r.CreationCompletedAt = null);

        var response = await PutAsync(app);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
        AssertPrevious(row);
        Assert.Equal(0, row.Revision);
    }

    [Fact]
    public async Task A_runtime_manager_that_is_unavailable_is_a_503_and_the_deployment_is_not_touched()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        app.Runtime.Available = false;

        var response = await PutAsync(app);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
        AssertPrevious(row);
        Assert.Equal(DeploymentRepository.StatusRunning, row.Status);
        Assert.Equal(0, row.Revision);
    }

    // ---- the Runtime Manager says no ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(422, true, 422, "restored")]
    [InlineData(502, true, 502, "restored")]
    [InlineData(503, true, 503, "restored")]
    [InlineData(500, true, 500, "restored")]
    [InlineData(503, null, 503, "not changed")]
    [InlineData(409, null, 409, "not changed")]
    [InlineData(404, null, 409, "not changed")]
    [InlineData(400, null, 500, "not changed")]
    public async Task A_failed_update_puts_the_previous_configuration_back_and_the_deployment_stays_wanted_and_counted(int fromRuntime, bool? rolledBack, int toUser, string said)
    {
        await using var app = DeployApp.Start(maxDeployments: 1);
        var row = Seed(app);
        app.Runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(Failure((HttpStatusCode)fromRuntime, rolledBack, "The image declares VOLUME (/data)."));

        var response = await PutAsync(app);

        Assert.Equal((HttpStatusCode)toUser, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Runtime Manager rejected", text);                              // internals stay internal
        Assert.Contains(said == "restored" ? "previous version was restored" : "was not changed", text);
        if (fromRuntime == 422) Assert.Contains("VOLUME", text);

        Assert.Single(app.Runtime.ReplaceCalls);                                               // no second attempt: the Runtime Manager already said what became of it
        AssertPrevious(row);
        Assert.NotNull(row.LastError);
        Assert.Empty(app.Runtime.StopCalls);                                                   // never torn down
        Assert.Contains(row, await app.Repo.GetForUserAsync(DeployApp.UserId, default));       // still listed ...
        Assert.Equal(HttpStatusCode.Conflict, (await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody("second-app")))).StatusCode);   // ... and its slot is still taken
    }

    [Fact]
    public async Task A_rolled_back_update_gets_the_status_the_runtime_manager_reports()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        app.Runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));
        app.Runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(Failure(HttpStatusCode.InternalServerError, rolledBack: true));

        await PutAsync(app);

        Assert.Equal(DeploymentRepository.StatusRunning, row.Status);
        AssertPrevious(row);
    }

    [Fact]
    public async Task A_failed_rollback_leaves_the_previous_configuration_on_the_record_marks_it_failed_and_never_deletes_it()
    {
        await using var app = DeployApp.Start(maxDeployments: 1);
        var row = Seed(app);
        app.Runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(Failure(HttpStatusCode.InternalServerError, rolledBack: false));

        var response = await PutAsync(app);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("could not be restored yet", await response.Content.ReadAsStringAsync());
        Assert.Single(app.Runtime.ReplaceCalls);                                               // the Runtime Manager keeps trying by itself; no competing request
        AssertPrevious(row);                                                                   // the record holds what the Runtime Manager keeps trying to run
        Assert.Equal(DeploymentRepository.StatusFailed, row.Status);                           // honest, and NOT terminal (StoppedAt stays null)
        Assert.NotNull(row.LastError);
        Assert.Empty(app.Runtime.StopCalls);
        Assert.Contains(row, await app.Repo.GetForUserAsync(DeployApp.UserId, default));
    }

    public static TheoryData<string> UnknownOutcomes => new() { "timeout", "no-header-500", "no-header-502", "surprise" };

    [Theory]
    [MemberData(nameof(UnknownOutcomes))]
    public async Task When_nobody_knows_what_the_runtime_manager_did_the_previous_configuration_is_put_back_there_and_on_the_record(string how)
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        app.Runtime.ReplaceBehavior = (req, _) => req.ImageRef == Image('a')
            ? Task.FromResult(Applied(req, "restored"))                                          // the restoring request is answered
            : Task.FromException<StartResponse>(how switch
            {
                "timeout" => new RuntimeException("Runtime Manager replace request timed out after 300 s"),
                "no-header-500" => Failure(HttpStatusCode.InternalServerError, null),
                "no-header-502" => Failure(HttpStatusCode.BadGateway, null),
                _ => new InvalidOperationException("surprise"),
            });

        var response = await PutAsync(app);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal([Image('b'), Image('a')], app.Runtime.ReplaceCalls.Select(c => c.ImageRef).ToArray());   // what was asked, then the previous configuration
        Assert.Equal(("9090", "8080"), (app.Runtime.ReplaceCalls[0].Port.ToString(), app.Runtime.ReplaceCalls[1].Port.ToString()));
        AssertPrevious(row);
        Assert.Empty(app.Runtime.StopCalls);
    }

    [Fact]
    public async Task When_the_outcome_is_unknown_and_the_previous_configuration_cannot_be_put_back_either_the_update_stays_open_for_the_reconciliation()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        app.Runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(new RuntimeException("Runtime Manager replace request timed out after 300 s"));

        var response = await PutAsync(app);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(2, app.Runtime.ReplaceCalls.Count);
        Assert.NotNull(row.UpdateStartedAt);                                                   // still marked: nothing is guessed
        Assert.Equal(DeploymentRepository.StatusUpdating, row.Status);
        Assert.Equal(Image('a'), DeploymentConfig.TryParse(row.PreviousConfigJson)!.ImageRef); // the previous configuration is still saved
        Assert.Null(row.StoppedAt);
        Assert.Empty(app.Runtime.StopCalls);

        // The status says what is going on, and a new update is refused until it is resolved.
        var get = JsonDocument.Parse(await (await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}"))).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("updating", get.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await PutAsync(app)).StatusCode);

        // The reconciliation of a later pass (here: the Runtime Manager answers again) puts the previous configuration back.
        app.Runtime.ReplaceBehavior = (req, _) => Task.FromResult(Applied(req, "restored"));
        app.Runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));
        app.Clock.Advance(TimeSpan.FromMinutes(16));                                            // not this process's own update any more
        await Service(app).ReconcileAsync(CancellationToken.None);
        AssertPrevious(row);
    }

    [Fact]
    public async Task A_database_failure_while_recording_the_rollback_leaves_the_update_open_and_it_is_resolved_later()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        app.Runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(Failure(HttpStatusCode.BadGateway, rolledBack: true));
        app.Repo.OnWrite = op => { if (op == "rollback-update") throw new InvalidOperationException("db down"); };

        var response = await PutAsync(app);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.NotNull(row.UpdateStartedAt);
        Assert.Null(row.StoppedAt);

        app.Repo.OnWrite = null;
        app.Runtime.ReplaceBehavior = null;
        app.Runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));
        app.Clock.Advance(TimeSpan.FromMinutes(16));
        await Service(app).ReconcileAsync(CancellationToken.None);
        AssertPrevious(row);
    }

    // ---- concurrent updates -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_updates_of_one_deployment_take_turns_exactly_one_runs_and_the_others_are_refused()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var inReplace = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        app.Runtime.ReplaceBehavior = async (req, _) => { inReplace.TrySetResult(); await release.Task; return Applied(req); };

        var first = PutAsync(app);
        await inReplace.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var others = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => PutAsync(app, body: Body(digest: 'c'))));
        Assert.All(others, r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));

        // While it runs, the status is "updating" (not what the Runtime Manager momentarily says about a container being replaced).
        app.Runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Starting));
        var get = JsonDocument.Parse(await (await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}"))).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("updating", get.GetProperty("status").GetString());
        var list = JsonDocument.Parse(await (await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/deploy/deployments"))).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("updating", list[0].GetProperty("status").GetString());

        release.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);

        Assert.Single(app.Runtime.ReplaceCalls);
        AssertNew(row);
        Assert.Equal(1, row.Revision);
        Assert.Null(row.UpdateStartedAt);
    }

    [Fact]
    public async Task Simultaneous_updates_never_both_begin()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        app.Runtime.ReplaceBehavior = async (req, _) => { await Task.Delay(50); return Applied(req); };

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => PutAsync(app, body: Body(digest: "bcdef0123456"[i]))));

        // Whatever the interleaving (a late one may start after an early one finished), every response is a clean 200 or 409 and the row is consistent.
        Assert.All(responses, r => Assert.True(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict, $"got {(int)r.StatusCode}"));
        var ok = responses.Count(r => r.StatusCode == HttpStatusCode.OK);
        Assert.True(ok >= 1);
        Assert.Equal(ok, app.Runtime.ReplaceCalls.Count);
        Assert.Equal(ok, row.Revision);
        Assert.Null(row.UpdateStartedAt);
        Assert.Equal(app.Runtime.ReplaceCalls[^1].ImageRef, row.ImageRef);                      // the record is the last one that ran, as a whole
    }

    // ---- cancellation -------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_that_goes_away_does_not_interrupt_the_update_it_still_ends_completed_or_rolled_back(bool succeeds)
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var inReplace = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var cancelledInside = true;
        app.Runtime.ReplaceBehavior = async (req, ct) =>
        {
            inReplace.TrySetResult();
            await release.Task;
            cancelledInside = ct.IsCancellationRequested;                                       // the request's token must not reach the Runtime Manager call
            return succeeds ? Applied(req) : throw Failure(HttpStatusCode.BadGateway, rolledBack: true);
        };
        using var cts = new CancellationTokenSource();

        var request = PutAsync(app, ct: cts.Token);
        await inReplace.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await Task.Delay(300);                                                                  // the server has noticed the disconnect

        Assert.NotNull(row.UpdateStartedAt);                                                    // still being updated: neither abandoned, nor rolled back behind the Runtime Manager's back
        Assert.Null(row.StoppedAt);

        release.SetResult();
        await UntilAsync(() => row.UpdateStartedAt is null);

        Assert.False(cancelledInside);
        Assert.Null(row.StoppedAt);
        Assert.Empty(app.Runtime.StopCalls);
        if (succeeds) { AssertNew(row); Assert.Equal(DeploymentRepository.StatusStarting, row.Status); }
        else AssertPrevious(row);
    }

    [Fact]
    public async Task A_shutdown_in_the_middle_of_an_update_leaves_it_open_and_the_next_process_rolls_it_back_it_never_deletes_the_deployment()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var inReplace = new TaskCompletionSource();
        app.Runtime.ReplaceBehavior = async (_, ct) => { inReplace.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return null!; };

        var request = PutAsync(app);
        await inReplace.Task.WaitAsync(TimeSpan.FromSeconds(10));
        app.App.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().StopApplication();   // the Deploy API is going down
        try { await request; } catch (Exception) { /* the connection may be cut: the answer does not matter, the row does */ }

        // What a crash would have left behind: the marker, the NEW configuration as the record's, and the previous one saved.
        Assert.NotNull(row.UpdateStartedAt);
        Assert.Null(row.StoppedAt);
        Assert.Equal(Image('a'), DeploymentConfig.TryParse(row.PreviousConfigJson)!.ImageRef);
        AssertNew(row);

        // The next process: a new tracker and a later clock. The Runtime Manager holds the deployment.
        var clock = new FakeClock(app.Clock.GetUtcNow().AddMinutes(1));
        var runtime = app.Runtime;
        runtime.ReplaceBehavior = null;
        runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));
        await Service(app.Repo, runtime, clock).ReconcileAsync(CancellationToken.None);

        AssertPrevious(row);
        Assert.Equal(Image('a'), runtime.ReplaceCalls[^1].ImageRef);                             // the previous configuration was put back on the Runtime Manager
        Assert.Empty(runtime.StopCalls);
        Assert.Single(app.Repo.All);
    }

    // ---- deletion races ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_delete_during_the_update_wins_the_record_stays_deleted_and_the_teardown_is_asked_for_again()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        app.Runtime.ReplaceBehavior = async (_, _) =>
        {
            using var delete = await app.Client.SendAsync(app.Request(HttpMethod.Delete, $"/api/deploy/deployments/{Id}"));
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            throw Failure(HttpStatusCode.Conflict, null);                                       // what the Runtime Manager answers a replacement the delete cancelled: nothing restored
        };

        var response = await PutAsync(app);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("deleted", await response.Content.ReadAsStringAsync());
        Assert.NotNull(row.StoppedAt);
        Assert.NotNull(row.DeleteConfirmedAt);
        Assert.Equal(2, app.Runtime.StopCalls.Count);                                           // the delete's own call and the re-assertion after the update stopped
        Assert.Equal(DeploymentStatus.Stopped.ToString().ToLowerInvariant(), row.Status);      // a deleted deployment is never shown as updating/starting again
        Assert.Single(app.Runtime.ReplaceCalls);                                                // and nothing was restored on top of the delete
    }

    [Fact]
    public async Task A_delete_that_overtakes_a_successful_replacement_is_re_asserted_and_the_user_is_told()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        app.Runtime.ReplaceBehavior = async (req, _) =>
        {
            using var delete = await app.Client.SendAsync(app.Request(HttpMethod.Delete, $"/api/deploy/deployments/{Id}"));
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);                          // answered before the replacement landed
            return Applied(req);                                                                // ... which then created the container anyway
        };

        var response = await PutAsync(app);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(2, app.Runtime.StopCalls.Count);
        Assert.NotNull(row.StoppedAt);
        Assert.NotNull(row.DeleteConfirmedAt);
        Assert.NotEqual(DeploymentRepository.StatusStarting, row.Status);
        Assert.Null(row.UpdatedAt);                                                             // the update was not recorded as done
    }

    [Fact]
    public async Task A_delete_between_the_replacement_and_its_completion_is_still_caught()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var armed = true;
        app.Repo.OnWrite = op =>
        {
            if (op != "complete-update" || !armed) return;
            armed = false;
            app.Repo.RequestDeletionAsync(Id, DateTimeOffset.UtcNow, DeploymentRepository.StatusDeleting, null, default).GetAwaiter().GetResult();   // lands right before the completion
        };

        var response = await PutAsync(app);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.NotNull(row.StoppedAt);
        Assert.Single(app.Runtime.StopCalls);                                                   // the update asked for the teardown once more
        Assert.Null(row.UpdatedAt);
        Assert.NotNull(row.DeleteConfirmedAt);
    }

    [Fact]
    public async Task A_delete_after_a_failed_update_still_frees_the_slot_it_is_the_only_thing_that_does()
    {
        await using var app = DeployApp.Start(maxDeployments: 1);
        var row = Seed(app);
        app.Runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(Failure(HttpStatusCode.BadGateway, rolledBack: true));
        await PutAsync(app);
        Assert.Equal(HttpStatusCode.Conflict, (await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody("second-app")))).StatusCode);

        using var delete = await app.Client.SendAsync(app.Request(HttpMethod.Delete, $"/api/deploy/deployments/{Id}"));

        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody("second-app")))).StatusCode);
        Assert.NotNull(row.StoppedAt);
    }

    // ---- the Deploy API died in the middle of an update ------------------------------------------------------------------------------------

    private static ReconciliationService Service(DeployApp app, DeployOptions? options = null) => Service(app.Repo, app.Runtime, app.Clock, options);

    private static ReconciliationService Service(FakeDeploymentRepository repo, FakeRuntimeClient runtime, FakeClock clock, DeployOptions? options = null)
    {
        var o = options ?? new DeployOptions();
        var (scopes, _) = Scopes(repo, runtime, clock, o);
        return new ReconciliationService(scopes, Microsoft.Extensions.Options.Options.Create(o), clock, NullLogger<ReconciliationService>.Instance);
    }

    /// <summary>What a Deploy API that died right after the begin leaves: the NEW configuration on the row, the old one saved, the marker set.</summary>
    private static async Task<Deployment> InterruptedAsync(FakeDeploymentRepository repo, FakeClock clock, Action<Deployment>? tweak = null)
    {
        var row = Row(Id);
        row.Port = 8080; row.MemoryMb = 256; row.CpuCores = 0.25; row.DiskMb = 512; row.HealthCheckPath = "/health"; row.EnvVarsJson = "{\"MODE\":\"old\"}";
        repo.Seed(row);
        var next = new DeploymentConfig(Image('b'), 9090, 384, 0.5, 1024, "/ready", TestEnvironment.Stored(TestEnvironment.Shared, ("MODE", "new")));
        var begin = await repo.TryBeginUpdateAsync(Id, DeployApp.UserId, next, clock.GetUtcNow(), default);
        Assert.Equal(UpdateBeginOutcome.Started, begin.Outcome);
        tweak?.Invoke(row);
        return row;
    }

    [Theory]
    [InlineData(DeploymentStatus.Running)]
    [InlineData(DeploymentStatus.Starting)]
    [InlineData(DeploymentStatus.Failed)]
    public async Task An_interrupted_update_is_rolled_back_by_putting_the_previous_configuration_back_the_deployment_is_never_deleted(DeploymentStatus held)
    {
        var repo = new FakeDeploymentRepository(); var runtime = new FakeRuntimeClient(); var clock = new FakeClock();
        var row = await InterruptedAsync(repo, clock);
        runtime.SetStatus(Id, RuntimeStatus(Id, held));
        clock.Advance(TimeSpan.FromMinutes(1));                                                 // the Deploy API restarted

        await Service(repo, runtime, clock).ReconcileAsync(CancellationToken.None);

        var call = Assert.Single(runtime.ReplaceCalls);
        Assert.Equal((Id, Image('a'), 8080, 256, "/health", "old"), (call.DeploymentId, call.ImageRef, call.Port, call.MemoryMb, call.HealthCheckPath, call.EnvVars["MODE"]));
        Assert.Equal(DeployApp.UserId.ToString("D"), call.OwnerId);
        AssertPrevious(row);
        Assert.Equal(held.ToString().ToLowerInvariant(), row.Status);                          // idle again: from here the ordinary rules copy the Runtime Manager's status
        Assert.Empty(runtime.StopCalls);                                                        // not deleted
        Assert.Empty(runtime.StartCalls);                                                       // not "started" as a missing deployment either
    }

    [Fact]
    public async Task An_interrupted_update_of_a_deployment_the_runtime_manager_no_longer_holds_starts_the_previous_configuration_instead_of_letting_the_record_be_deleted()
    {
        var repo = new FakeDeploymentRepository(); var runtime = new FakeRuntimeClient(); var clock = new FakeClock();
        var row = await InterruptedAsync(repo, clock);
        runtime.StartBehavior = (req, _) => { runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running)); return Task.FromResult(Applied(req)); };
        clock.Advance(TimeSpan.FromMinutes(1));

        await Service(repo, runtime, clock).ReconcileAsync(CancellationToken.None);

        var start = Assert.Single(runtime.StartCalls);                                          // nothing to replace there: the previous configuration is started
        Assert.Equal((Image('a'), 8080), (start.ImageRef, start.Port));
        Assert.Empty(runtime.ReplaceCalls);
        AssertPrevious(row);                                                                    // the saved configuration is not lost, and the record is not deleted
        Assert.Empty(runtime.StopCalls);
    }

    [Fact]
    public async Task An_update_that_is_running_in_this_process_is_left_alone_by_the_reconciliation_even_when_the_runtime_manager_does_not_know_the_deployment()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var inReplace = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        app.Runtime.ReplaceBehavior = async (req, _) => { inReplace.TrySetResult(); await release.Task; return Applied(req); };
        var put = PutAsync(app);
        await inReplace.Task.WaitAsync(TimeSpan.FromSeconds(10));
        app.Clock.Advance(TimeSpan.FromHours(2));                                               // even an update that has been running "too long" is not touched while this process runs it

        var service = new ReconciliationService(app.App.Services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Options.Options.Create(app.Options), app.Clock, NullLogger<ReconciliationService>.Instance);
        await service.ReconcileAsync(CancellationToken.None);                                   // the Runtime Manager has no status for it (it is being replaced)

        Assert.Null(row.StoppedAt);                                                             // not deleted, not marked failed, not rolled back under the running update
        Assert.NotNull(row.UpdateStartedAt);
        Assert.Equal(DeploymentRepository.StatusUpdating, row.Status);
        Assert.Empty(app.Runtime.StopCalls);
        Assert.Single(app.Runtime.ReplaceCalls);

        release.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await put).StatusCode);
        AssertNew(row);
    }

    [Fact]
    public async Task An_update_that_nobody_in_this_process_runs_is_only_taken_over_after_the_interruption_threshold()
    {
        var repo = new FakeDeploymentRepository(); var runtime = new FakeRuntimeClient(); var clock = new FakeClock();
        var row = await InterruptedAsync(repo, clock);                                          // begun at "now"; this process started at "now" too
        runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));
        var service = Service(repo, runtime, clock);

        await service.ReconcileAsync(CancellationToken.None);
        Assert.Empty(runtime.ReplaceCalls);                                                     // could be another instance's live update
        Assert.NotNull(row.UpdateStartedAt);

        clock.Advance(TimeSpan.FromMinutes(16));
        await service.ReconcileAsync(CancellationToken.None);

        Assert.Single(runtime.ReplaceCalls);
        AssertPrevious(row);
    }

    [Fact]
    public async Task A_recovery_that_keeps_failing_is_retried_a_bounded_number_of_times_then_the_record_gets_the_previous_configuration_and_says_failed()
    {
        var repo = new FakeDeploymentRepository(); var runtime = new FakeRuntimeClient(); var clock = new FakeClock();
        var row = await InterruptedAsync(repo, clock);
        runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));
        runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(Failure(HttpStatusCode.InternalServerError, rolledBack: true));
        clock.Advance(TimeSpan.FromMinutes(1));
        var service = Service(repo, runtime, clock, new DeployOptions { UpdateRecoveryMaxAttempts = 3 });

        for (var pass = 1; pass <= 3; pass++)
        {
            await service.ReconcileAsync(CancellationToken.None);
            Assert.Equal(pass, runtime.ReplaceCalls.Count);
            Assert.NotNull(row.UpdateStartedAt);                                                // still open, with the saved configuration intact
            Assert.Equal(Image('a'), DeploymentConfig.TryParse(row.PreviousConfigJson)!.ImageRef);
        }

        await service.ReconcileAsync(CancellationToken.None);                                   // the bound is reached: no fourth request

        Assert.Equal(3, runtime.ReplaceCalls.Count);
        AssertPrevious(row);                                                                    // idle, previous configuration on the record: the user can push again, or delete
        Assert.Empty(runtime.StopCalls);
    }

    [Fact]
    public async Task An_interrupted_update_whose_saved_configuration_is_unreadable_is_not_touched_at_all()
    {
        var repo = new FakeDeploymentRepository(); var runtime = new FakeRuntimeClient(); var clock = new FakeClock();
        var row = await InterruptedAsync(repo, clock, r => r.PreviousConfigJson = "{ this is not a configuration");
        runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));
        clock.Advance(TimeSpan.FromMinutes(1));

        await Service(repo, runtime, clock).ReconcileAsync(CancellationToken.None);

        Assert.Empty(runtime.ReplaceCalls);
        Assert.Empty(runtime.StopCalls);
        Assert.NotNull(row.UpdateStartedAt);                                                    // the marker stays so that the problem is seen
        Assert.Null(row.StoppedAt);
        AssertNew(row);
    }

    [Fact]
    public async Task A_runtime_manager_that_cannot_be_reached_leaves_an_interrupted_update_for_a_later_pass()
    {
        var repo = new FakeDeploymentRepository(); var runtime = new FakeRuntimeClient(); var clock = new FakeClock();
        var row = await InterruptedAsync(repo, clock);
        runtime.Available = false;
        clock.Advance(TimeSpan.FromMinutes(1));
        var service = Service(repo, runtime, clock);

        await service.ReconcileAsync(CancellationToken.None);
        Assert.NotNull(row.UpdateStartedAt);
        Assert.Empty(runtime.ReplaceCalls);

        runtime.Available = true;
        runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));
        await service.ReconcileAsync(CancellationToken.None);
        AssertPrevious(row);
    }

    [Fact]
    public async Task A_delete_that_overtakes_the_recovery_wins()
    {
        var repo = new FakeDeploymentRepository(); var runtime = new FakeRuntimeClient(); var clock = new FakeClock();
        var row = await InterruptedAsync(repo, clock);
        runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Running));
        runtime.ReplaceBehavior = async (req, _) =>
        {
            await repo.RequestDeletionAsync(Id, DateTimeOffset.UtcNow, DeploymentRepository.StatusDeleting, null, default);   // the user deletes while the recovery restores
            return Applied(req);
        };
        clock.Advance(TimeSpan.FromMinutes(1));

        await Service(repo, runtime, clock).ReconcileAsync(CancellationToken.None);

        Assert.NotNull(row.StoppedAt);
        Assert.Single(runtime.StopCalls);                                                       // what the recovery put back is removed again
        Assert.NotNull(row.DeleteConfirmedAt);
    }

    [Fact]
    public async Task The_reconciliation_leaves_the_status_of_a_row_that_is_being_updated_alone()
    {
        var repo = new FakeDeploymentRepository(); var runtime = new FakeRuntimeClient(); var clock = new FakeClock();
        var row = await InterruptedAsync(repo, clock);
        runtime.SetStatus(Id, RuntimeStatus(Id, DeploymentStatus.Stopped));                      // would normally trigger a restart of the stopped deployment
        var service = Service(repo, runtime, clock);                                             // same process: the update is "young"

        await service.ReconcileAsync(CancellationToken.None);

        Assert.Equal(DeploymentRepository.StatusUpdating, row.Status);
        Assert.Empty(runtime.StartCalls);
        Assert.Empty(runtime.StopCalls);
    }
}
