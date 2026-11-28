using System.Net;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>The NAMES of a deployment's build-time variables, as a CLI push reports them: stored and shown, kept by everything that does not rebuild the image, restored by a rollback, validated, and never values.</summary>
public sealed class DeployBuildVariablesTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";

    private static object Body(object? buildVariables, string? image = null, bool omit = false)
    {
        var dictionary = new Dictionary<string, object?>
        {
            ["name"] = "test-app",
            ["imageRef"] = image ?? $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app@sha256:{new string('a', 64)}",
            ["port"] = 8080, ["memoryMb"] = 256, ["cpuCores"] = 0.25, ["diskMb"] = 512, ["healthCheckPath"] = "/health",
        };
        if (!omit) dictionary["buildVariables"] = buildVariables;
        return dictionary;
    }

    private static Deployment Seed(DeployApp app, string? build = "{\"args\":[\"NEXT_PUBLIC_A\"],\"secrets\":[\"NPM_TOKEN\"]}")
    {
        var row = Row(Id);
        row.EnvVarsJson = TestEnvironment.Stored(TestEnvironment.Shared, ("MODE", "x"));
        row.BuildVarsJson = build;
        app.Repo.Seed(row);
        return row;
    }

    private static string Image(char c) => $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app@sha256:{new string(c, 64)}";

    [Fact]
    public async Task A_creation_records_the_reported_names_sorted_and_the_response_shows_them()
    {
        await using var app = DeployApp.Start();

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", Body(new { args = new[] { "VITE_B", "NEXT_PUBLIC_A" }, secrets = new[] { "NPM_TOKEN" } })));
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(["NEXT_PUBLIC_A", "VITE_B"], json.GetProperty("buildVariables").GetProperty("args").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["NPM_TOKEN"], json.GetProperty("buildVariables").GetProperty("secrets").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("{\"args\":[\"NEXT_PUBLIC_A\",\"VITE_B\"],\"secrets\":[\"NPM_TOKEN\"]}", app.Repo.All.Single().BuildVarsJson);
    }

    [Fact]
    public async Task A_client_that_reports_nothing_leaves_it_null_and_the_response_says_nothing_was_reported()
    {
        await using var app = DeployApp.Start();

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", Body(null, omit: true)));
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Null(app.Repo.All.Single().BuildVarsJson);
        Assert.True(!json.TryGetProperty("buildVariables", out var v) || v.ValueKind == JsonValueKind.Null);
    }

    public static IEnumerable<object[]> Invalid()
    {
        yield return ["bad name", new { args = new[] { "1BAD" } }];
        yield return ["a value pasted as a name", new { args = new[] { "https://secret-host.example/x?token=abc" } }];
        yield return ["duplicate", new { args = new[] { "A", "A" } }];
        yield return ["both kinds", new { args = new[] { "A" }, secrets = new[] { "A" } }];
        yield return ["too many", new { args = Enumerable.Range(0, 129).Select(i => $"V{i}").ToArray() }];
        yield return ["empty name", new { secrets = new[] { "" } }];
    }

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task Invalid_names_are_refused_before_anything_exists_and_are_never_echoed(string why, object build)
    {
        _ = why;
        await using var app = DeployApp.Start();

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", Body(build)));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(app.Repo.All);
        Assert.DoesNotContain("secret-host", text);
        Assert.DoesNotContain("token=abc", text);
    }

    [Fact]
    public async Task An_update_without_the_field_keeps_the_recorded_names_and_one_with_it_replaces_them()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        var keep = await app.Client.SendAsync(app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}", Body(null, Image('b'), omit: true)));
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        Assert.Equal("{\"args\":[\"NEXT_PUBLIC_A\"],\"secrets\":[\"NPM_TOKEN\"]}", row.BuildVarsJson);

        var replace = await app.Client.SendAsync(app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}", Body(new { args = new[] { "VITE_X" }, secrets = Array.Empty<string>() }, Image('c'))));
        Assert.Equal(HttpStatusCode.OK, replace.StatusCode);
        Assert.Equal("{\"args\":[\"VITE_X\"],\"secrets\":[]}", row.BuildVarsJson);
    }

    [Fact]
    public async Task A_restart_and_an_environment_change_never_touch_the_build_names()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var before = row.BuildVarsJson;

        await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/restart"));
        await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/env", new { set = new[] { new { name = "NEW_KEY", value = "1" } } }));

        Assert.Equal(before, row.BuildVarsJson);
    }

    [Fact]
    public async Task A_rolled_back_update_restores_the_previous_build_names_with_the_previous_image()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var before = row.BuildVarsJson;
        var calls = 0;
        app.Runtime.ReplaceBehavior = (r, _) => ++calls == 1
            ? throw new RuntimeException("rejected (BadGateway)", HttpStatusCode.BadGateway, "the new version never became healthy") { RolledBack = true }
            : Task.FromResult(new StartResponse { DeploymentId = r.DeploymentId, ContainerId = "n", PublicUrl = "https://test-app.awid.tech", AppliedMemoryMb = r.MemoryMb, AppliedCpuCores = r.CpuCores, AppliedDiskMb = r.DiskMb, AppliedPidsLimit = r.PidsLimit });

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}", Body(new { args = new[] { "BROKEN" } }, Image('d'))));

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(before, row.BuildVarsJson);
    }

    [Fact]
    public async Task The_list_and_the_detail_show_the_names_and_never_anything_else()
    {
        await using var app = DeployApp.Start();
        Seed(app);

        var detail = await (await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}"))).Content.ReadAsStringAsync();
        var list = await (await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/deploy/deployments"))).Content.ReadAsStringAsync();

        foreach (var text in new[] { detail, list })
        {
            Assert.Contains("NEXT_PUBLIC_A", text);
            Assert.Contains("NPM_TOKEN", text);
        }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1]")]
    [InlineData("{\"args\": 5}")]
    public void Damaged_stored_text_is_read_as_nothing_reported(string stored)
    {
        var parsed = BuildVariableMeta.Parse(stored);

        Assert.True(parsed is null || (parsed.Args!.Count == 0 && parsed.Secrets!.Count == 0));
    }

    [Fact]
    public void A_snapshot_saved_before_the_field_existed_is_still_readable()
    {
        var old = "{\"ImageRef\":\"x/y\",\"Port\":8080,\"MemoryMb\":256,\"CpuCores\":0.25,\"DiskMb\":512,\"HealthCheckPath\":\"/health\",\"EnvVarsJson\":\"dp1:x\",\"EnvMetaJson\":null}";

        Assert.Null(DeploymentConfig.TryParse(old)!.BuildVarsJson);
    }
}
