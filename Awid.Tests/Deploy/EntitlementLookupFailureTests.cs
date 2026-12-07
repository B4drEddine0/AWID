using System.Net;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>
/// A Core that cannot give an entitlement decision (it rejects the Deploy API's service token, its internal API is off, it fails, it does not answer) is a PROBLEM OF THE PLATFORM: 503
/// "Access could not be checked", never 403 "Beta access required", which says the user's account has no access. On 2026-11-20 a wrong Deploy-to-Gateway service secret made every create
/// answer 403 "Beta access required" for a user who had access; the real cause (the Core's 401) was only in the Deploy API's journal. Whatever the cause, nothing is created, replaced or
/// started - a failing lookup never grants access - and a genuine "no access" answer is still the 403.
/// </summary>
public sealed class EntitlementLookupFailureTests
{
    private const string CoreSecret = "lookup-failure-core-secret";
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";

    private sealed class Core : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private Core(WebApplication app, string address) { _app = app; Address = address; }
        public string Address { get; }

        public static async Task<Core> StartAsync(Func<HttpContext, Task> answer)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            app.MapGet("/api/internal/users/{id}/entitlements", async (HttpContext context) => { await answer(context); });
            await app.StartAsync();
            return new Core(app, app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First());
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    private static DeployApp DeployAgainst(Core core) => DeployApp.Start(o => { o.CoreUrl = core.Address; o.DeployCoreServiceSecret = CoreSecret; }, realCoreApi: true);

    private static Deployment Seed(DeployApp app)
    {
        var row = Row(Id);
        row.Port = 8080; row.MemoryMb = 256; row.CpuCores = 0.25; row.DiskMb = 512; row.HealthCheckPath = "/health";
        row.EnvVarsJson = TestEnvironment.Stored(TestEnvironment.Shared, ("MODE", "old"));
        app.Repo.Seed(row);
        return row;
    }

    private static object UpdateBody() => new
    {
        name = "test-app", imageRef = $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app@sha256:{new string('b', 64)}",
        port = 9090, memoryMb = 256, cpuCores = 0.25, diskMb = 512, healthCheckPath = "/ready",
    };

    public static TheoryData<int> FailureStatuses => new() { 401, 403, 404, 500, 502, 503 };

    [Theory]
    [MemberData(nameof(FailureStatuses))]
    public async Task A_create_when_the_core_cannot_decide_is_a_503_that_blames_the_platform_and_creates_and_starts_nothing(int status)
    {
        await using var core = await Core.StartAsync(context => { context.Response.StatusCode = status; return Task.CompletedTask; });
        await using var deploy = DeployAgainst(core);

        using var response = await deploy.Client.SendAsync(deploy.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody()));

        Assert.True(response.StatusCode == HttpStatusCode.ServiceUnavailable, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Access could not be checked", body.GetProperty("title").GetString());
        Assert.Contains("not of your account", body.GetProperty("detail").GetString());
        Assert.Contains("Nothing was created", body.GetProperty("detail").GetString());
        Assert.DoesNotContain("Beta", body.ToString());
        Assert.DoesNotContain(CoreSecret, body.ToString());
        Assert.Empty(deploy.Repo.All);
        Assert.Empty(deploy.Runtime.StartCalls);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task An_update_or_a_restart_when_the_core_cannot_decide_is_a_503_and_changes_nothing(int status)
    {
        await using var core = await Core.StartAsync(context => { context.Response.StatusCode = status; return Task.CompletedTask; });
        await using var deploy = DeployAgainst(core);
        var row = Seed(deploy);
        var original = row.EnvVarsJson;

        using var update = await deploy.Client.SendAsync(deploy.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}", UpdateBody()));
        using var restart = await deploy.Client.SendAsync(deploy.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/restart"));

        foreach (var response in new[] { update, restart })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync();
            Assert.Contains("Access could not be checked", text);
            Assert.Contains("Your deployment was not changed", text);
        }

        Assert.Empty(deploy.Runtime.ReplaceCalls);
        Assert.Equal((0, null, original), (row.Revision, row.UpdateStartedAt, row.EnvVarsJson));
    }

    [Fact]
    public async Task A_core_that_does_not_answer_in_time_or_drops_the_connection_is_the_same_503_not_a_500_and_not_a_403()
    {
        await using var core = await Core.StartAsync(context =>
        {
            context.Abort();                                                                     // the connection dies without an answer
            return Task.CompletedTask;
        });
        await using var deploy = DeployAgainst(core);

        using var response = await deploy.Client.SendAsync(deploy.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody()));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("Access could not be checked", await response.Content.ReadAsStringAsync());
        Assert.Empty(deploy.Repo.All);
    }

    [Fact]
    public async Task A_core_that_answers_there_is_no_access_is_still_a_403_about_the_users_plan()
    {
        await using var core = await Core.StartAsync(context => context.Response.WriteAsJsonAsync(new { userId = DeployApp.UserId, deploy = (object?)null, access = "none" }));
        await using var deploy = DeployAgainst(core);

        using var response = await deploy.Client.SendAsync(deploy.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);                             // the user's account, as before
        Assert.Equal("Paid plan required", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("title").GetString());
        Assert.Empty(deploy.Repo.All);
    }

    [Fact]
    public async Task A_core_that_answers_payment_due_is_a_403_that_says_the_payment_failed_and_access_comes_back_by_itself()
    {
        await using var core = await Core.StartAsync(context => context.Response.WriteAsJsonAsync(new { userId = DeployApp.UserId, deploy = (object?)null, access = "payment_due" }));
        await using var deploy = DeployAgainst(core);

        using var response = await deploy.Client.SendAsync(deploy.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Payment required", problem.GetProperty("title").GetString());
        Assert.Contains("did not go through", problem.GetProperty("detail").GetString());
        Assert.Contains("never deleted", problem.GetProperty("detail").GetString());
        Assert.Empty(deploy.Repo.All);
    }

    [Fact]
    public async Task The_exception_names_the_cause_for_the_operator_and_never_carries_a_token()
    {
        Assert.Contains("Deploy:DeployCoreServiceSecret", new CoreApiException(HttpStatusCode.Unauthorized).Message);
        Assert.Contains("Gateway:DeployServiceTokenSha256", new CoreApiException(HttpStatusCode.NotFound).Message);
        Assert.Contains("Deploy:CoreUrl", new CoreApiException(HttpStatusCode.Redirect).Message);
        Assert.DoesNotContain(CoreSecret, new CoreApiException(HttpStatusCode.Unauthorized).Message);
        await Task.CompletedTask;
    }
}
