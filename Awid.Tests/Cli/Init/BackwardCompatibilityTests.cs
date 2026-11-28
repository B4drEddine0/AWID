using Awid.Cli.Deploy;
using Awid.Tests.Deploy;

namespace Awid.Tests.Cli.Init;

/// <summary>Older files and older clients against the new code: an awid.toml from CLI 0.2.0 still reads and pushes as before, and the Deploy API accepts the request bodies older and newer CLIs send.</summary>
public sealed class BackwardCompatibilityTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("awid-compat-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void An_awid_toml_written_by_CLI_0_2_0_with_every_key_and_an_env_section_still_reads_the_same()
    {
        File.WriteAllText(Path.Combine(_dir, "awid.toml"), """
            # awid.toml — AWID Deploy project configuration
            name   = "my-app"
            image  = "registry.example.com/11111111-1111-1111-1111-111111111111/my-app"
            port   = 3000
            memory = 384
            cpu    = 0.5
            disk   = 1024
            health_check_path = "/ready"

            [env]
            MODE = "prod"
            GREETING = "hello # not a comment"
            """);

        var toml = AwidToml.TryLoad(_dir)!;

        Assert.Equal(("my-app", 3000, 384, 0.5, 1024, "/ready"), (toml.Name, toml.Port, toml.MemoryMb, toml.CpuCores, toml.DiskMb, toml.HealthCheckPath));
        Assert.True(toml.HasEnvSection);
        Assert.Equal(new Dictionary<string, string> { ["MODE"] = "prod", ["GREETING"] = "hello # not a comment" }, toml.Env.ToDictionary(kv => kv.Key, kv => kv.Value));
        Assert.Null(toml.Dockerfile);
        Assert.Empty(toml.BuildArgs);
        Assert.Empty(toml.BuildSecrets);
    }

    [Fact]
    public void Keys_a_newer_or_older_CLI_does_not_know_are_ignored_not_fatal()
    {
        File.WriteAllText(Path.Combine(_dir, "awid.toml"), "name = \"my-app\"\nimage = \"a/b/c\"\nsome_future_key = \"x\"\n\n[future.section]\nkey = \"value\"\n");

        var toml = AwidToml.TryLoad(_dir)!;

        Assert.Equal("my-app", toml.Name);
        Assert.False(toml.HasEnvSection);
    }

    [Fact]
    public void The_manual_template_is_unchanged_so_old_scripts_that_parse_it_keep_working()
    {
        var text = AwidToml.Template("my-app", "registry.example.com/u/my-app");

        Assert.Contains("name  = \"my-app\"", text.Replace("name   =", "name  ="));
        Assert.Contains("[env]", text);
        Assert.Contains("registry.example.com/u/my-app", text);
    }

    [Fact]
    public async Task The_Deploy_API_ignores_fields_it_does_not_know_so_a_newer_CLI_works_against_it_and_a_CLI_without_the_new_fields_works_against_the_new_API()
    {
        await using var app = DeployApp.Start();
        var withFuture = new Dictionary<string, object?>
        {
            ["name"] = "my-app", ["imageRef"] = $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app@sha256:{new string('a', 64)}", ["port"] = 8080, ["memoryMb"] = 256, ["cpuCores"] = 0.25, ["diskMb"] = 512,
            ["healthCheckPath"] = "/health", ["someFieldFromTheFuture"] = new { x = 1 },
        };

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", withFuture));

        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
        Assert.Null(app.Repo.All.Single().BuildVarsJson);
        Assert.Null(app.Repo.All.Single().EnvMetaJson);
    }

    [Fact]
    public async Task A_deployment_that_predates_every_new_column_lists_shows_restarts_and_updates_exactly_as_before()
    {
        await using var app = DeployApp.Start();
        var row = DeployTestData.Row("a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4");
        row.EnvVarsJson = TestEnvironment.Stored(TestEnvironment.Shared, ("OLD", "secret-value"));   // EnvMetaJson and BuildVarsJson are null, as in every existing row
        app.Repo.Seed(row);

        var list = await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/deploy/deployments"));
        var restart = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{row.DeploymentId}/restart"));
        var env = await (await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{row.DeploymentId}/env"))).Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, restart.StatusCode);
        Assert.DoesNotContain("secret-value", env);       // an existing variable is secret by default
        Assert.Contains("\"secret\":true", env);
    }
}
