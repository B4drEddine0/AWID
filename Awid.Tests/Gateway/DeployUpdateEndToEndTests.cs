using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awid.ControlPlane.Services;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Awid.Tests.Deploy;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>
/// Stage 4: the REAL Gateway proxy in front of the REAL Deploy API (its endpoints, updater and in-memory repository; only the Runtime Manager is faked). What the Gateway promises
/// - the owner's identity, the Deploy API's answers handed back unchanged, an audit trail, a request that is never repeated - and what the Deploy API promises - an update that
/// is finished or rolled back whatever the caller does - are checked together, including an update that outlives the Gateway's timeout.
/// </summary>
public sealed class DeployUpdateEndToEndTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private const string Path = "/api/deploy/deployments/" + Id;

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static Dictionary<string, string?> GatewayFor(DeployApp deploy, string? updateTimeout = null)
    {
        var s = new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = Sha256(DeployApp.Token),
            ["Gateway:GatewayDeployServiceSecret"] = DeployApp.Token,
            ["Gateway:DeployApiUrl"] = deploy.Address,
        };
        if (updateTimeout is not null) s["Gateway:DeployUpdateTimeout"] = updateTimeout;
        return s;
    }

    private static async Task<Guid> UserIdAsync(ApiClient user)
    {
        using var me = await user.Http.GetAsync("/api/me");
        return Guid.Parse(JsonDocument.Parse(await me.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!);
    }

    private static string Image(Guid user, char digest) => $"{DeployApp.AcrHost}/{user:D}/app@sha256:{new string(digest, 64)}";

    private static object Body(Guid user, char digest = 'b', string name = "test-app") => new
    {
        name, imageRef = Image(user, digest), port = 9090, memoryMb = 384, cpuCores = 0.5, diskMb = 1024, healthCheckPath = "/ready",
        envVars = new Dictionary<string, string> { ["MODE"] = "new" },
    };

    private static Deployment Seed(DeployApp deploy, Guid owner)
    {
        var row = DeployTestData.Row(Id, DeploymentRepository.StatusRunning, owner);
        row.Port = 8080; row.MemoryMb = 256; row.CpuCores = 0.25; row.DiskMb = 512; row.HealthCheckPath = "/health"; row.EnvVarsJson = "{\"MODE\":\"old\"}";
        deploy.Repo.Seed(row);
        return row;
    }

    private sealed record Audit(string Type, string? Detail);

    private static async Task<List<Audit>> AuditAsync(ControlPlaneHost host)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        return await db.AuditEvents.AsNoTracking().Where(a => a.Type.StartsWith("deploy.")).OrderBy(a => a.CreatedAt).Select(a => new Audit(a.Type, a.Detail)).ToListAsync();
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition(), "the condition was not reached in time");
    }

    private static StartResponse Applied(StartRequest r) => new()
    {
        DeploymentId = r.DeploymentId, ContainerId = "n1", PublicUrl = "https://test-app.awid.tech",
        AppliedMemoryMb = r.MemoryMb, AppliedCpuCores = r.CpuCores, AppliedDiskMb = r.DiskMb, AppliedPidsLimit = r.PidsLimit,
    };

    [PostgresFact]
    public async Task An_update_through_the_gateway_reaches_the_deployment_of_the_authenticated_owner_and_is_audited()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await ControlPlaneHost.StartAsync(GatewayFor(deploy));
        using var user = await host.CreateUserAsync("e2e-ok@example.com");
        var userId = await UserIdAsync(user);
        var row = Seed(deploy, userId);

        using var response = await user.Http.PutAsync(Path, JsonContent.Create(Body(userId)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal((Id, "test-app", "https://test-app.awid.tech"), (body.GetProperty("deploymentId").GetString(), body.GetProperty("name").GetString(), body.GetProperty("publicUrl").GetString()));
        var call = Assert.Single(deploy.Runtime.ReplaceCalls);
        Assert.Equal((userId.ToString("D"), Image(userId, 'b')), (call.OwnerId, call.ImageRef));      // the Gateway's identity became the namespace owner
        Assert.Equal((Image(userId, 'b'), 9090, "/ready"), (row.ImageRef, row.Port, row.HealthCheckPath));
        Assert.Null(row.UpdateStartedAt);
        Assert.Equal([new Audit(AuditTypes.DeployUpdated, $"{Path} status=200")], await AuditAsync(host));
    }

    [PostgresFact]
    public async Task Another_users_update_of_the_deployment_is_a_404_changes_nothing_and_is_not_audited_and_an_update_by_the_owner_still_works()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await ControlPlaneHost.StartAsync(GatewayFor(deploy));
        using var owner = await host.CreateUserAsync("e2e-owner@example.com");
        using var intruder = await host.CreateUserAsync("e2e-intruder@example.com");
        var ownerId = await UserIdAsync(owner);
        var intruderId = await UserIdAsync(intruder);
        var row = Seed(deploy, ownerId);

        using var refused = await intruder.Http.PutAsync(Path, JsonContent.Create(Body(intruderId)));

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Empty(deploy.Runtime.ReplaceCalls);
        Assert.Equal(Image(ownerId, 'a'), row.ImageRef);
        Assert.Equal(0, row.Revision);
        Assert.Empty(await AuditAsync(host));

        using var allowed = await owner.Http.PutAsync(Path, JsonContent.Create(Body(ownerId)));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [PostgresFact]
    public async Task A_name_change_and_an_invalid_body_are_400s_that_reach_the_caller_with_their_reasons_and_change_nothing()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await ControlPlaneHost.StartAsync(GatewayFor(deploy));
        using var user = await host.CreateUserAsync("e2e-400@example.com");
        var userId = await UserIdAsync(user);
        var row = Seed(deploy, userId);

        using var rename = await user.Http.PutAsync(Path, JsonContent.Create(Body(userId, name: "another-name")));
        using var invalid = await user.Http.PutAsync(Path, JsonContent.Create(new { name = "test-app", imageRef = "nginx@sha256:" + new string('a', 64), port = 0 }));

        Assert.Equal(HttpStatusCode.BadRequest, rename.StatusCode);
        Assert.Contains("cannot be changed", await rename.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(deploy.Runtime.ReplaceCalls);
        Assert.Equal((Image(userId, 'a'), 0), (row.ImageRef, row.Revision));
        Assert.Empty(await AuditAsync(host));                                                     // refused on their face
    }

    [PostgresFact]
    public async Task A_failed_update_reaches_the_caller_with_the_deploy_apis_message_the_old_version_is_back_and_the_audit_says_failed()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await ControlPlaneHost.StartAsync(GatewayFor(deploy));
        using var user = await host.CreateUserAsync("e2e-fail@example.com");
        var userId = await UserIdAsync(user);
        var row = Seed(deploy, userId);
        deploy.Runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(
            new RuntimeException("rejected", HttpStatusCode.UnprocessableEntity, "The image declares VOLUME (/data).") { RolledBack = true });

        using var response = await user.Http.PutAsync(Path, JsonContent.Create(Body(userId)));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("VOLUME", text);
        Assert.Contains("previous version was restored", text);
        Assert.Equal(Image(userId, 'a'), row.ImageRef);                                          // rolled back on the record
        Assert.Null(row.StoppedAt);
        Assert.Equal([new Audit(AuditTypes.DeployUpdateFailed, $"{Path} status=422")], await AuditAsync(host));
    }

    [PostgresFact]
    public async Task An_update_that_outlives_the_gateways_timeout_is_a_504_unknown_but_still_completes_and_the_next_status_read_shows_it()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await ControlPlaneHost.StartAsync(GatewayFor(deploy, updateTimeout: "00:00:01"));
        using var user = await host.CreateUserAsync("e2e-slow@example.com");
        var userId = await UserIdAsync(user);
        var row = Seed(deploy, userId);
        var release = new TaskCompletionSource();
        deploy.Runtime.ReplaceBehavior = async (req, _) => { await release.Task; return Applied(req); };

        using var timedOut = await user.Http.PutAsync(Path, JsonContent.Create(Body(userId)));

        Assert.Equal(HttpStatusCode.GatewayTimeout, timedOut.StatusCode);
        Assert.Equal("unknown", JsonDocument.Parse(await timedOut.Content.ReadAsStringAsync()).RootElement.GetProperty("outcome").GetString());

        // The Gateway has given up and its request to the Deploy API is gone, but the update has not been touched: the deployment says it is being updated ...
        Assert.NotNull(row.UpdateStartedAt);
        using var during = await user.Http.GetAsync(Path);
        Assert.Equal("updating", JsonDocument.Parse(await during.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString());
        // ... and a second push now is refused by the Deploy API, not queued or run twice.
        using var second = await user.Http.PutAsync(Path, JsonContent.Create(Body(userId, 'c')));
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

        release.SetResult();
        await UntilAsync(() => row.UpdateStartedAt is null);

        Assert.Equal(Image(userId, 'b'), row.ImageRef);                                          // the update finished although nobody was waiting
        using var after = await user.Http.GetAsync(Path);
        Assert.NotEqual("updating", JsonDocument.Parse(await after.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString());
        Assert.Single(deploy.Runtime.ReplaceCalls);                                               // never repeated, by the Gateway or by anyone

        var audit = await AuditAsync(host);
        Assert.Equal([AuditTypes.DeployUpdateUnconfirmed, AuditTypes.DeployUpdateFailed], audit.Select(a => a.Type).ToArray());   // the timeout, then the refused second push
        Assert.Equal($"{Path} timeout", audit[0].Detail);
    }

    [PostgresFact]
    public async Task A_caller_that_goes_away_during_an_update_does_not_stop_it_and_a_rollback_after_that_is_recorded_on_the_deployment()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await ControlPlaneHost.StartAsync(GatewayFor(deploy));
        using var user = await host.CreateUserAsync("e2e-gone@example.com");
        var userId = await UserIdAsync(user);
        var row = Seed(deploy, userId);
        var arrived = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        deploy.Runtime.ReplaceBehavior = async (_, _) =>
        {
            arrived.TrySetResult();
            await release.Task;
            throw new RuntimeException("rejected", HttpStatusCode.BadGateway, "pull failed") { RolledBack = true };
        };
        using var cts = new CancellationTokenSource();

        var request = user.Http.PutAsync(Path, JsonContent.Create(Body(userId)), cts.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await UntilAsync(() => AuditAsync(host).GetAwaiter().GetResult().Count == 1);
        Assert.NotNull(row.UpdateStartedAt);                                                      // the caller left; the update did not

        release.SetResult();
        await UntilAsync(() => row.UpdateStartedAt is null);

        Assert.Equal(Image(userId, 'a'), row.ImageRef);                                          // rolled back, not left half done
        Assert.Null(row.StoppedAt);
        Assert.Equal(AuditTypes.DeployUpdateUnconfirmed, Assert.Single(await AuditAsync(host)).Type);
    }

    [PostgresFact]
    public async Task Simultaneous_updates_through_the_gateway_run_once_the_rest_are_409_and_every_request_is_forwarded_exactly_once()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await ControlPlaneHost.StartAsync(GatewayFor(deploy));
        using var user = await host.CreateUserAsync("e2e-race@example.com");
        var userId = await UserIdAsync(user);
        var row = Seed(deploy, userId);
        var arrived = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        deploy.Runtime.ReplaceBehavior = async (req, _) => { arrived.TrySetResult(); await release.Task; return Applied(req); };

        var first = user.Http.PutAsync(Path, JsonContent.Create(Body(userId)));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var others = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => user.Http.PutAsync(Path, JsonContent.Create(Body(userId, 'c')))));
        Assert.All(others, r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        release.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);

        Assert.Single(deploy.Runtime.ReplaceCalls);
        Assert.Equal((Image(userId, 'b'), 1), (row.ImageRef, row.Revision));
        var types = (await AuditAsync(host)).Select(a => a.Type).ToList();
        Assert.Equal(1, types.Count(t => t == AuditTypes.DeployUpdated));
        Assert.Equal(4, types.Count(t => t == AuditTypes.DeployUpdateFailed));
    }
}
