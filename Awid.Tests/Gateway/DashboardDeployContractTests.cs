using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Awid.Tests.Deploy;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// Stage 6: what the dashboard's Deploy pages (<c>dashboard/src</c>) depend on, checked where it is produced: a browser-like session (cookie + the CSRF header, no bearer token) calling the REAL
/// Gateway in front of the REAL Deploy API. The dashboard reads <c>updatedAt</c>, the configuration and the NAMES of the environment variables, never a value; it updates with a PUT; and it tells
/// what became of an update whose answer was lost from the deployment's own record (its status and <c>updatedAt</c>) and from the gateway's <c>outcome: "unknown"</c> answer. The TypeScript side
/// of the same contract is tested in <c>dashboard/src/deploy-update.test.tsx</c>.
/// </summary>
public sealed class DashboardDeployContractTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private const string Path = "/api/deploy/deployments/" + Id;

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static async Task<ControlPlaneHost> HostAsync(DeployApp deploy, string? updateTimeout = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = Sha256(DeployApp.Token),
            ["Gateway:GatewayDeployServiceSecret"] = DeployApp.Token,
            ["Gateway:DeployApiUrl"] = deploy.Address,
        };
        if (updateTimeout is not null) settings["Gateway:DeployUpdateTimeout"] = updateTimeout;
        return await ControlPlaneHost.StartAsync(settings);
    }

    private static async Task<Guid> UserIdAsync(ApiClient user)
    {
        using var me = await user.Http.GetAsync("/api/me");
        return Guid.Parse(JsonDocument.Parse(await me.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!);
    }

    private static string Image(Guid user, char digest) => $"{DeployApp.AcrHost}/{user:D}/my-app@sha256:{new string(digest, 64)}";

    private static Deployment Seed(DeployApp deploy, Guid owner)
    {
        var row = DeployTestData.Row(Id, DeploymentRepository.StatusRunning, owner);
        row.Name = "my-app"; row.PublicUrl = "https://my-app.awid.tech"; row.ImageRef = Image(owner, 'a');
        row.Port = 8080; row.MemoryMb = 256; row.CpuCores = 0.25; row.DiskMb = 512; row.HealthCheckPath = "/health";
        row.EnvVarsJson = "{\"API_KEY\":\"super-secret-api-key\",\"DB_URL\":\"super-secret-db-url\"}";
        deploy.Repo.Seed(row);
        return row;
    }

    private static object Body(Guid user, char digest = 'b') => new
    {
        name = "my-app", imageRef = Image(user, digest), port = 9090, memoryMb = 384, cpuCores = 0.5, diskMb = 1024, healthCheckPath = "/ready",
        envVars = new Dictionary<string, string> { ["NEW_KEY"] = "super-secret-new-value" },
    };

    private static StartResponse Applied(StartRequest r) => new()
    {
        DeploymentId = r.DeploymentId, ContainerId = "n1", PublicUrl = "https://my-app.awid.tech",
        AppliedMemoryMb = r.MemoryMb, AppliedCpuCores = r.CpuCores, AppliedDiskMb = r.DiskMb, AppliedPidsLimit = r.PidsLimit,
    };

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition(), "the condition was not reached in time");
    }

    [PostgresFact]
    public async Task The_list_and_the_details_carry_exactly_what_the_dashboard_reads_and_never_an_environment_value()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await HostAsync(deploy);
        using var user = await host.CreateUserAsync("dash-read@example.com");
        var userId = await UserIdAsync(user);
        var row = Seed(deploy, userId);
        row.UpdatedAt = new DateTimeOffset(2026, 11, 23, 15, 30, 0, TimeSpan.Zero);

        using var list = await user.Http.GetAsync("/api/deploy/deployments");
        using var detail = await user.Http.GetAsync(Path);

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var listText = await list.Content.ReadAsStringAsync();
        var detailText = await detail.Content.ReadAsStringAsync();
        foreach (var text in new[] { listText, detailText })
        {
            Assert.DoesNotContain("super-secret-api-key", text);                                    // the values are secrets: only the names reach the browser
            Assert.DoesNotContain("super-secret-db-url", text);
        }

        var item = JsonDocument.Parse(listText).RootElement[0];
        foreach (var d in new[] { item, JsonDocument.Parse(detailText).RootElement })
        {
            Assert.Equal((Id, "my-app", "https://my-app.awid.tech", "running"),
                (d.GetProperty("deploymentId").GetString(), d.GetProperty("name").GetString(), d.GetProperty("publicUrl").GetString(), d.GetProperty("status").GetString()));
            Assert.Equal(new DateTimeOffset(2026, 11, 23, 15, 30, 0, TimeSpan.Zero), d.GetProperty("updatedAt").GetDateTimeOffset());
            Assert.Equal((Image(userId, 'a'), 8080, 256, 0.25, 512, "/health"),
                (d.GetProperty("imageRef").GetString(), d.GetProperty("port").GetInt32(), d.GetProperty("memoryMb").GetInt32(), d.GetProperty("cpuCores").GetDouble(), d.GetProperty("diskMb").GetInt32(), d.GetProperty("healthCheckPath").GetString()));
            Assert.Equal(["API_KEY", "DB_URL"], d.GetProperty("envVarNames").EnumerateArray().Select(e => e.GetString()).ToArray());
        }
    }

    [PostgresFact]
    public async Task A_session_updates_with_a_put_and_the_answer_and_the_next_reading_show_the_new_configuration_and_the_update_time()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await HostAsync(deploy);
        using var user = await host.CreateUserAsync("dash-put@example.com");
        var userId = await UserIdAsync(user);
        var row = Seed(deploy, userId);

        using var response = await user.Http.PutAsync(Path, JsonContent.Create(Body(userId)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answer = await JsonOf(response);
        Assert.Equal((Id, "my-app", Image(userId, 'b'), 9090), (answer.GetProperty("deploymentId").GetString(), answer.GetProperty("name").GetString(), answer.GetProperty("imageRef").GetString(), answer.GetProperty("port").GetInt32()));
        Assert.Equal(["NEW_KEY"], answer.GetProperty("envVarNames").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.NotEqual(JsonValueKind.Null, answer.GetProperty("updatedAt").ValueKind);
        Assert.DoesNotContain("super-secret", await response.Content.ReadAsStringAsync());

        var after = await JsonOf(await user.Http.GetAsync(Path));
        Assert.Equal(answer.GetProperty("updatedAt").GetDateTimeOffset(), after.GetProperty("updatedAt").GetDateTimeOffset());
        Assert.Equal(Image(userId, 'b'), after.GetProperty("imageRef").GetString());
        Assert.Equal(row.UpdatedAt, after.GetProperty("updatedAt").GetDateTimeOffset());
    }

    [PostgresFact]
    public async Task The_dashboards_update_needs_the_csrf_header_and_a_session_like_every_other_change()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await HostAsync(deploy);
        using var user = await host.CreateUserAsync("dash-csrf@example.com");
        var userId = await UserIdAsync(user);
        Seed(deploy, userId);
        using var noCsrf = new HttpClient(new HttpClientHandler { CookieContainer = user.Cookies, UseCookies = true }) { BaseAddress = host.Gateway.BaseUri };
        using var anonymous = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        anonymous.DefaultRequestHeaders.Add(Awid.Gateway.ControlPlane.ApiEndpoints.CsrfHeader, "1");

        Assert.Equal(HttpStatusCode.Forbidden, (await noCsrf.PutAsync(Path, JsonContent.Create(Body(userId)))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PutAsync(Path, JsonContent.Create(Body(userId)))).StatusCode);

        Assert.Empty(deploy.Runtime.ReplaceCalls);
    }

    [PostgresFact]
    public async Task While_an_update_runs_the_status_is_updating_and_when_it_outlives_the_gateway_the_answer_says_unknown_in_a_form_the_dashboard_reads_then_the_record_settles_it()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await HostAsync(deploy, updateTimeout: "00:00:01");
        using var user = await host.CreateUserAsync("dash-slow@example.com");
        var userId = await UserIdAsync(user);
        var row = Seed(deploy, userId);
        var beforeUpdatedAt = row.UpdatedAt;
        var release = new TaskCompletionSource();
        deploy.Runtime.ReplaceBehavior = async (req, _) => { await release.Task; return Applied(req); };

        using var timedOut = await user.Http.PutAsync(Path, JsonContent.Create(Body(userId)));

        // What the dashboard's describeDeployError reads: a problem WITH a body, status 504, and outcome "unknown".
        Assert.Equal(HttpStatusCode.GatewayTimeout, timedOut.StatusCode);
        Assert.Equal("application/problem+json", timedOut.Content.Headers.ContentType!.MediaType);
        var problem = await JsonOf(timedOut);
        Assert.Equal("unknown", problem.GetProperty("outcome").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("detail").GetString()));

        // The record says "updating" with the configuration being applied, and updatedAt has not moved.
        var during = await JsonOf(await user.Http.GetAsync(Path));
        Assert.Equal("updating", during.GetProperty("status").GetString());
        Assert.Equal(Image(userId, 'b'), during.GetProperty("imageRef").GetString());
        Assert.Equal(beforeUpdatedAt, during.TryGetProperty("updatedAt", out var u) && u.ValueKind != JsonValueKind.Null ? u.GetDateTimeOffset() : null);

        release.SetResult();
        await UntilAsync(() => row.UpdateStartedAt is null);

        var after = await JsonOf(await user.Http.GetAsync(Path));
        Assert.NotEqual("updating", after.GetProperty("status").GetString());
        Assert.NotEqual(beforeUpdatedAt, after.GetProperty("updatedAt").GetDateTimeOffset());       // moved: this is how the dashboard knows the update was applied
        Assert.Single(deploy.Runtime.ReplaceCalls);
    }

    [PostgresFact]
    public async Task A_failed_update_leaves_updated_at_alone_and_the_reason_on_the_record_which_is_how_the_dashboard_knows_it_did_not_take_effect()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await HostAsync(deploy, updateTimeout: "00:00:01");
        using var user = await host.CreateUserAsync("dash-fail@example.com");
        var userId = await UserIdAsync(user);
        var row = Seed(deploy, userId);
        var release = new TaskCompletionSource();
        deploy.Runtime.ReplaceBehavior = async (_, _) =>
        {
            await release.Task;
            throw new RuntimeException("rejected", HttpStatusCode.BadGateway, "the image could not be pulled") { RolledBack = true };
        };

        using var timedOut = await user.Http.PutAsync(Path, JsonContent.Create(Body(userId)));
        Assert.Equal(HttpStatusCode.GatewayTimeout, timedOut.StatusCode);
        release.SetResult();
        await UntilAsync(() => row.UpdateStartedAt is null);

        var after = await JsonOf(await user.Http.GetAsync(Path));
        Assert.NotEqual("updating", after.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("updatedAt").ValueKind);                  // unchanged: the previous version is what runs
        Assert.Contains("previous version was restored", after.GetProperty("lastError").GetString());
        Assert.Equal(Image(userId, 'a'), after.GetProperty("imageRef").GetString());                // and the configuration shown is the previous one again
    }

    [PostgresFact]
    public async Task A_second_update_while_one_runs_is_a_409_with_a_reason_the_dashboard_shows()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await HostAsync(deploy);
        using var user = await host.CreateUserAsync("dash-409@example.com");
        var userId = await UserIdAsync(user);
        Seed(deploy, userId);
        var inReplace = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        deploy.Runtime.ReplaceBehavior = async (req, _) => { inReplace.TrySetResult(); await release.Task; return Applied(req); };
        var first = user.Http.PutAsync(Path, JsonContent.Create(Body(userId)));
        await inReplace.Task.WaitAsync(TimeSpan.FromSeconds(30));

        using var second = await user.Http.PutAsync(Path, JsonContent.Create(Body(userId, 'c')));

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var problem = await JsonOf(second);
        Assert.Equal("Update in progress", problem.GetProperty("title").GetString());
        Assert.Contains("still in progress", problem.GetProperty("detail").GetString());
        release.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        Assert.Single(deploy.Runtime.ReplaceCalls);
    }

    [PostgresFact]
    public async Task Another_users_session_cannot_read_or_update_the_deployment()
    {
        await using var deploy = DeployApp.Start();
        await using var host = await HostAsync(deploy);
        using var owner = await host.CreateUserAsync("dash-owner@example.com");
        using var other = await host.CreateUserAsync("dash-other@example.com");
        var ownerId = await UserIdAsync(owner);
        var otherId = await UserIdAsync(other);
        Seed(deploy, ownerId);

        Assert.Equal(HttpStatusCode.NotFound, (await other.Http.GetAsync(Path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Http.PutAsync(Path, JsonContent.Create(Body(otherId)))).StatusCode);
        Assert.Equal("[]", (await other.Http.GetStringAsync("/api/deploy/deployments")).Replace(" ", ""));
        Assert.Empty(deploy.Runtime.ReplaceCalls);
    }
}
