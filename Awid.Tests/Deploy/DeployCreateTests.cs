using System.Net;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>
/// N14, D7, D11: a create request is validated at the Deploy API boundary (before any record exists) with the same rules the Runtime Manager enforces;
/// the owner of the image namespace is the authenticated user; a failed start is terminal (it no longer counts against the limit) and its cleanup goes through
/// the durable confirmed-delete mechanism; the record says what Docker verifiably applied.
/// </summary>
public sealed class DeployCreateTests
{
    private static async Task<HttpResponseMessage> CreateAsync(DeployApp app, object? body = null, Guid? user = null) =>
        await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", body ?? DeployApp.ValidBody(user: user), user));

    private static string Digest => new('a', 64);
    private static string Ns(Guid? user = null) => (user ?? DeployApp.UserId).ToString("D");

    private static object Body(string? name = null, int? port = null, int? memoryMb = null, double? cpuCores = null, int? diskMb = null,
        string? healthCheckPath = null, string? imageRef = null, Dictionary<string, string>? env = null) => new
    {
        name = name ?? "my-app",
        imageRef = imageRef ?? $"{DeployApp.AcrHost}/{Ns()}/app@sha256:{Digest}",
        port = port ?? 8080, memoryMb = memoryMb ?? 256, cpuCores = cpuCores ?? 0.25, diskMb = diskMb ?? 512,
        healthCheckPath = healthCheckPath ?? "/health",
        envVars = env ?? new Dictionary<string, string>(),
    };

    // ---- validation at the boundary -------------------------------------------------------------------------------------------------

    public static TheoryData<string, object> Invalid => new()
    {
        { "name with upper case", Body(name: "My-App") },
        { "name with dot", Body(name: "my.app") },
        { "reserved name", Body(name: "deploy") },
        { "name too long", Body(name: new string('a', 64)) },
        { "port 0", Body(port: 0) },
        { "port too high", Body(port: 70000) },
        { "negative port", Body(port: -1) },
        { "memory 0", Body(memoryMb: 0) },
        { "memory negative", Body(memoryMb: -256) },
        { "memory below minimum", Body(memoryMb: 31) },
        { "cpu 0", Body(cpuCores: 0) },
        { "cpu negative", Body(cpuCores: -1) },
        { "cpu below minimum", Body(cpuCores: 0.01) },
        { "disk 0", Body(diskMb: 0) },
        { "disk negative", Body(diskMb: -1) },
        { "disk below minimum", Body(diskMb: 63) },
        { "health path without slash", Body(healthCheckPath: "health") },
        { "health path with space", Body(healthCheckPath: "/he alth") },
        { "invalid environment variable name", Body(env: new Dictionary<string, string> { ["1BAD"] = "x" }) },
        { "environment variable name with space", Body(env: new Dictionary<string, string> { ["A B"] = "x" }) },
        { "image on docker hub", Body(imageRef: "nginx@sha256:" + new string('a', 64)) },
        { "image with a tag", Body(imageRef: $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app:latest") },
        { "image name only", Body(imageRef: $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app") },
        { "image from another registry", Body(imageRef: $"evil.azurecr.io/{DeployApp.UserId:D}/app@sha256:{new string('a', 64)}") },
        { "image in another users namespace", Body(imageRef: $"{DeployApp.AcrHost}/33333333-3333-3333-3333-333333333333/app@sha256:{new string('a', 64)}") },
        { "image with a loopback registry", Body(imageRef: $"127.0.0.1:5000/{DeployApp.UserId:D}/app@sha256:{new string('a', 64)}") },
        { "bare image id", Body(imageRef: "sha256:" + new string('a', 64)) },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task An_invalid_request_is_a_400_before_any_record_or_runtime_call(string why, object body)
    {
        await using var app = DeployApp.Start();

        var response = await CreateAsync(app, body);

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{why}: got {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        Assert.Empty(app.Repo.All);                    // no row, so no slot is taken and nothing needs cleaning up
        Assert.Empty(app.Runtime.StartCalls);
        Assert.Empty(app.Runtime.StopCalls);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.True(problem.GetProperty("errors").GetProperty("request").GetArrayLength() >= 1);   // and the user is told what is wrong
    }

    [Fact]
    public async Task A_valid_request_creates_the_row_and_starts_it_with_the_authenticated_user_as_the_owner()
    {
        await using var app = DeployApp.Start();

        var response = await CreateAsync(app);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var start = Assert.Single(app.Runtime.StartCalls);
        Assert.Equal(DeployApp.UserId.ToString("D"), start.OwnerId);
        Assert.Equal(128, start.PidsLimit);
        Assert.Single(app.Repo.All);
    }

    [Fact]
    public async Task A_created_deployment_is_marked_as_created_only_once_its_start_has_finished()
    {
        await using var app = DeployApp.Start();
        var observedDuringStart = new List<DateTimeOffset?>();
        app.Runtime.StartBehavior = (request, _) =>
        {
            observedDuringStart.Add(app.Repo.Find(request.DeploymentId)!.CreationCompletedAt);   // the row exists and is listed, but its first start is not over
            return Task.FromResult(new Awid.Runtime.StartResponse { DeploymentId = request.DeploymentId, ContainerId = "c1", PublicUrl = "https://my-app.awid.tech" });
        };

        var response = await CreateAsync(app);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal([(DateTimeOffset?)null], observedDuringStart);
        Assert.NotNull(Assert.Single(app.Repo.All).CreationCompletedAt);
    }

    [Fact]
    public async Task A_failed_start_never_gets_the_marker()
    {
        await using var app = DeployApp.Start();
        app.Runtime.StartBehavior = (_, _) => throw new RuntimeException("boom", System.Net.HttpStatusCode.InternalServerError);

        await CreateAsync(app);

        Assert.Null(Assert.Single(app.Repo.All).CreationCompletedAt);
    }

    [Fact]
    public async Task The_owner_is_never_taken_from_the_request_body()
    {
        await using var app = DeployApp.Start();
        var other = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var body = new
        {
            name = "my-app", imageRef = $"{DeployApp.AcrHost}/{other:D}/app@sha256:{Digest}",   // the image is in someone else's namespace ...
            ownerId = other.ToString("D"), userId = other,                                       // ... and the client claims to be that someone
            port = 8080, memoryMb = 256, cpuCores = 0.25, diskMb = 512, healthCheckPath = "/health",
        };

        var response = await CreateAsync(app, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);                          // refused: the authenticated user is the owner, whatever the body says
        Assert.Empty(app.Runtime.StartCalls);
    }

    [Fact]
    public async Task Another_users_request_uses_that_users_own_namespace()
    {
        await using var app = DeployApp.Start();
        var other = Guid.Parse("33333333-3333-3333-3333-333333333333");

        var response = await CreateAsync(app, DeployApp.ValidBody(user: other), other);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(other.ToString("D"), Assert.Single(app.Runtime.StartCalls).OwnerId);
    }

    [Fact]
    public async Task Requests_above_the_entitlement_are_refused_with_every_excess_and_nothing_is_created()
    {
        await using var app = DeployApp.Start();   // entitlement: 1024 MB, 2 cores, 4096 MB disk (no plan name: an older Core)

        var response = await CreateAsync(app, Body(memoryMb: 5000, cpuCores: 8, diskMb: 99999));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("PLAN_LIMIT_EXCEEDED", problem.GetProperty("code").GetString());
        Assert.Equal(
            "Deployment configuration exceeds your plan limits. Requested RAM: 5000 MB (maximum 1024 MB). Requested CPU: 8 CPU (maximum 2 CPU). Requested Disk: 99999 MB (maximum 4096 MB). " +
            "Reduce the requested resources or upgrade your plan. Nothing was created.",
            problem.GetProperty("detail").GetString());
        Assert.Empty(app.Runtime.StartCalls);
        Assert.Empty(app.Repo.All);
    }

    [Fact]
    public async Task Exactly_the_entitlement_is_accepted_and_recorded_as_asked()
    {
        await using var app = DeployApp.Start();   // entitlement: 1024 MB, 2 cores, 4096 MB disk

        var response = await CreateAsync(app, Body(memoryMb: 1024, cpuCores: 2, diskMb: 4096));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var start = Assert.Single(app.Runtime.StartCalls);
        Assert.Equal((1024, 2.0, 4096), (start.MemoryMb, start.CpuCores, start.DiskMb));
    }

    [Fact]
    public async Task The_record_says_what_the_runtime_manager_verifiably_applied()
    {
        await using var app = DeployApp.Start();
        app.Runtime.StartBehavior = (req, _) => Task.FromResult(new StartResponse
        {
            DeploymentId = req.DeploymentId, ContainerId = "c1", PublicUrl = $"https://{req.DeploymentName}.awid.tech",
            AppliedMemoryMb = 128, AppliedCpuCores = 0.1, AppliedDiskMb = 256, AppliedPidsLimit = 64,   // the Runtime Manager's maxima are lower than requested
        });

        var response = await CreateAsync(app);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var row = Assert.Single(app.Repo.All);
        Assert.Equal((128, 0.1, 256), (row.MemoryMb, row.CpuCores, row.DiskMb));
    }

    // ---- a failed start is terminal and cleaned up durably ------------------------------------------------------------------------

    [Theory]
    [InlineData("runtime-500")]
    [InlineData("timeout")]
    [InlineData("transport")]
    [InlineData("unexpected")]
    public async Task A_failed_start_is_terminal_frees_the_limit_slot_and_is_cleaned_up_through_the_confirmed_delete_path(string failure)
    {
        await using var app = DeployApp.Start(maxDeployments: 1);
        app.Runtime.StartBehavior = (_, _) => Task.FromException<StartResponse>(failure switch
        {
            "runtime-500" => new RuntimeException("Runtime Manager rejected start request (500)", HttpStatusCode.InternalServerError),
            "timeout" => new RuntimeException("Runtime Manager start request timed out after 300 s"),
            "transport" => new RuntimeException("Runtime Manager start request failed: HttpRequestException", new HttpRequestException()),
            _ => new InvalidOperationException("surprise"),
        });

        var response = await CreateAsync(app);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var row = Assert.Single(app.Repo.All);
        Assert.Equal(DeploymentRepository.StatusFailed, row.Status);                    // terminal ...
        Assert.NotNull(row.StoppedAt);
        Assert.NotNull(row.LastError);
        Assert.Equal([row.DeploymentId], app.Runtime.StopCalls);                        // ... the Runtime Manager was asked to clean up (a start can land late)
        Assert.NotNull(row.DeleteConfirmedAt);                                          // and confirmed it

        // The slot is free again: a second deployment can be created at once.
        app.Runtime.StartBehavior = null;
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(app, DeployApp.ValidBody("second-app"))).StatusCode);
    }

    [Fact]
    public async Task A_failed_start_whose_cleanup_is_not_confirmed_stays_pending_for_the_retry_loop()
    {
        await using var app = DeployApp.Start();
        app.Runtime.StartBehavior = (_, _) => Task.FromException<StartResponse>(new RuntimeException("start failed", HttpStatusCode.InternalServerError));
        app.Runtime.StopFailures.Enqueue(new RuntimeException("Runtime Manager is down"));

        await CreateAsync(app);

        var row = Assert.Single(app.Repo.All);
        Assert.Equal(DeploymentRepository.StatusFailed, row.Status);
        Assert.NotNull(row.StoppedAt);
        Assert.Null(row.DeleteConfirmedAt);
        Assert.Contains(row, await app.Repo.GetPendingDeletionsAsync(10, default));     // the retry loop will finish the cleanup
    }

    [Fact]
    public async Task A_runtime_manager_that_is_unavailable_is_a_503_and_a_terminal_row()
    {
        await using var app = DeployApp.Start();
        app.Runtime.Available = false;

        var response = await CreateAsync(app);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var row = Assert.Single(app.Repo.All);
        Assert.Equal(DeploymentRepository.StatusFailed, row.Status);
        Assert.NotNull(row.StoppedAt);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.BadGateway, HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Conflict, HttpStatusCode.Conflict)]
    public async Task A_refusal_the_user_can_act_on_is_passed_on_as_such(HttpStatusCode fromRuntime, HttpStatusCode toUser)
    {
        await using var app = DeployApp.Start();
        app.Runtime.StartBehavior = (_, _) => Task.FromException<StartResponse>(new RuntimeException("refused", fromRuntime, "The image declares VOLUME (/data); images that declare volumes are not accepted."));

        var response = await CreateAsync(app);

        Assert.Equal(toUser, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Runtime Manager rejected", text);                       // internals stay internal
        if (fromRuntime == HttpStatusCode.UnprocessableEntity) Assert.Contains("VOLUME", text);
        var row = Assert.Single(app.Repo.All);
        Assert.Equal(DeploymentRepository.StatusFailed, row.Status);
    }

    [Fact]
    public async Task A_caller_that_goes_away_in_the_middle_of_the_start_still_gets_a_durable_cleanup()
    {
        await using var app = DeployApp.Start();
        var inStart = new TaskCompletionSource();
        app.Runtime.StartBehavior = async (_, ct) => { inStart.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return null!; };
        using var cts = new CancellationTokenSource();

        var request = app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody()), cts.Token);
        await inStart.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        // The server notices the disconnect, records the failure and asks the Runtime Manager to clean up.
        for (var i = 0; i < 300 && app.Runtime.StopCalls.Count == 0; i++) await Task.Delay(20);
        var row = Assert.Single(app.Repo.All);
        Assert.Single(app.Runtime.StopCalls);
        Assert.NotNull(row.StoppedAt);
        Assert.Equal(DeploymentRepository.StatusFailed, row.Status);
    }

    // ---- a delete that overtakes the start (Stage 1.3 audit) -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_delete_that_overtakes_the_start_is_re_asserted_when_the_start_finishes_and_the_user_is_told()
    {
        // The row is listed from the moment it exists, so the user can delete it while the start is in flight. The delete reaches the Runtime Manager before the
        // start and is answered "nothing there" (confirmed); the start then creates the deployment. When it finishes, the Deploy API must notice and remove it.
        await using var app = DeployApp.Start();
        app.Runtime.StartBehavior = async (req, _) =>
        {
            using var delete = await app.Client.SendAsync(app.Request(HttpMethod.Delete, $"/api/deploy/deployments/{req.DeploymentId}"));
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);       // confirmed: nothing was there yet
            return new StartResponse { DeploymentId = req.DeploymentId, ContainerId = "c1", PublicUrl = $"https://{req.DeploymentName}.awid.tech", AppliedMemoryMb = req.MemoryMb, AppliedCpuCores = req.CpuCores, AppliedDiskMb = req.DiskMb, AppliedPidsLimit = req.PidsLimit };
        };

        var response = await CreateAsync(app);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var row = Assert.Single(app.Repo.All);
        Assert.Equal(2, app.Runtime.StopCalls.Count);                              // the delete's own call and the re-assertion after the start finished
        Assert.NotEqual(DeploymentRepository.StatusStarting, row.Status);          // a deleted deployment is never shown as starting again
        Assert.NotNull(row.StoppedAt);
        Assert.NotNull(row.DeleteConfirmedAt);
    }

    [Fact]
    public async Task A_late_status_write_never_brings_a_deleted_row_back()
    {
        await using var app = DeployApp.Start();
        var row = DeployTestData.Row("a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4", DeploymentRepository.StatusStarting);
        app.Repo.Seed(row);
        await app.Repo.RequestDeletionAsync(row.DeploymentId, DateTimeOffset.UtcNow, DeploymentRepository.StatusDeleting, null, default);

        await app.Repo.UpdateStatusAsync(row.DeploymentId, DeploymentRepository.StatusRunning, null, default);   // the create handler finishing late

        Assert.Equal(DeploymentRepository.StatusDeleting, row.Status);
    }

    [Fact]
    public async Task A_database_failure_while_recording_a_failed_start_does_not_hide_the_failure_from_the_caller()
    {
        await using var app = DeployApp.Start();
        app.Runtime.StartBehavior = (_, _) => Task.FromException<StartResponse>(new RuntimeException("start failed", HttpStatusCode.InternalServerError));
        app.Repo.OnWrite = op => { if (op == "request-deletion") throw new InvalidOperationException("db down"); };

        var response = await CreateAsync(app);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);   // reported
        Assert.Single(app.Runtime.StopCalls);                                    // AND the Runtime Manager was still asked to clean up what the start may have created
    }
}
