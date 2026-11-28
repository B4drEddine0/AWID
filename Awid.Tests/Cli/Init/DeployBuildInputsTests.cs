using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Cli.Deploy;

namespace Awid.Tests.Cli.Init;

/// <summary>
/// What 'awid deploy push' sends to 'docker build' after the init work: the Dockerfile named in awid.toml, the build arguments of [build.args], and the guards around them
/// (a credential is never a build argument; a Dockerfile outside the project folder is never built; secret files in the context are warned about). Uses the same fake docker and
/// fake gateway as the other push tests. A refusal must happen BEFORE anything is built or sent.
/// </summary>
public sealed class DeployBuildInputsTests : IAsyncDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("awid-buildinputs-").FullName;
    private readonly Timeline _timeline = new();
    private readonly FakeDocker _docker;
    private FakeGateway _gateway = null!;
    private readonly StringWriter _out = new(), _err = new();
    private readonly Dictionary<string, string> _shell = [];

    public DeployBuildInputsTests() => _docker = new FakeDocker(_timeline);

    private async Task StartAsync(string extraToml = "")
    {
        _gateway = await FakeGateway.StartAsync(_timeline);
        _docker.RepoDigestsJson = System.Text.Json.JsonSerializer.Serialize(new[] { $"{FakeGateway.Registry}/{_gateway.Namespace}/app@sha256:{new string('a', 64)}" });
        File.WriteAllText(Path.Combine(_work, "awid.toml"), $"name = \"app\"\nimage = \"{FakeGateway.Registry}/{_gateway.Namespace}/app\"\n{extraToml}");
    }

    private Task<int> PushAsync(params string[] extra)
    {
        var env = new Dictionary<string, string> { ["AWID_TOKEN"] = "test-token" };
        var settings = new CliSettings(Path.Combine(_work, "cfg"), name => env.GetValueOrDefault(name));
        return new DeployCommand(_out, _err, settings, _work, _docker, name => _shell.GetValueOrDefault(name), Path.Combine(_work, "tmp"), PushTiming.Default)
            .RunAsync(CommandLine.Parse(["push", "--gateway", _gateway.BaseUri.ToString(), .. extra]), CancellationToken.None);
    }

    private DockerCall Build() => Assert.Single(_docker.Verb("build"));

    private string Everything => _out.ToString() + _err.ToString();

    public async ValueTask DisposeAsync()
    {
        if (_gateway is not null) await _gateway.DisposeAsync();
        try { Directory.Delete(_work, true); } catch (IOException) { }
    }

    // ---- unchanged behaviour -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_configuration_without_the_new_keys_builds_exactly_as_before()
    {
        await StartAsync();

        var exit = await PushAsync();

        Assert.True(exit == ExitCodes.Success, Everything);
        Assert.Equal(["build", "--platform", "linux/amd64", "-t", $"{FakeGateway.Registry}/{_gateway.Namespace}/app:latest", "."], Build().Arguments);
    }

    [Fact]
    public async Task The_documented_no_cache_flag_works_as_a_bare_flag()
    {
        await StartAsync();

        var exit = await PushAsync("--no-cache");     // used to fail with "Option '--no-cache' requires a value"

        Assert.True(exit == ExitCodes.Success, Everything);
        Assert.Contains("--no-cache", Build().Arguments);
    }

    [Fact]
    public void The_new_flags_are_registered_as_flags_so_they_never_swallow_the_next_argument()
    {
        var parsed = CommandLine.Parse(["push", "--yes", "--allow-secret-build-arg", "--allow-env-removal", "--print", "--regenerate", "--secret", "--plain", "--stdin", "--no-cache", "--tag", "v1"]);

        Assert.Equal(["push"], parsed.Positionals);
        Assert.Equal("v1", parsed.Get("tag"));
        foreach (var flag in new[] { "yes", "allow-secret-build-arg", "allow-env-removal", "print", "regenerate", "secret", "plain", "stdin", "no-cache" })
            Assert.True(parsed.Has(flag), flag);
    }

    // ---- build arguments ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Build_args_from_awid_toml_are_passed_before_those_of_the_command_line()
    {
        await StartAsync("\n[build.args]\nNEXT_PUBLIC_API_URL = \"https://api.example.com\"\nNODE_ENV = \"production\"\n");

        var exit = await PushAsync("--build-arg", "EXTRA=1");

        Assert.True(exit == ExitCodes.Success, Everything);
        var args = Build().Arguments.ToList();
        Assert.Equal(["--build-arg", "NEXT_PUBLIC_API_URL=https://api.example.com", "--build-arg", "NODE_ENV=production", "--build-arg", "EXTRA=1"], args.Skip(3).Take(6));
        Assert.Equal("-t", args[9]);
    }

    [Theory]
    [InlineData("NPM_TOKEN")]
    [InlineData("GITHUB_TOKEN")]
    [InlineData("DB_PASSWORD")]
    [InlineData("STRIPE_SECRET_KEY")]
    [InlineData("API_KEY")]
    public async Task A_credential_looking_build_arg_in_awid_toml_is_refused_before_anything_is_built_or_sent(string name)
    {
        await StartAsync($"\n[build.args]\n{name} = \"abc123\"\n");

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains($"'{name}' looks like a credential", _err.ToString());
        Assert.Contains("--allow-secret-build-arg", _err.ToString());
        Assert.DoesNotContain("abc123", Everything);                 // the value is never echoed
        Assert.Empty(_docker.Calls);
        Assert.Empty(_gateway.Requests);
    }

    [Fact]
    public async Task A_credential_looking_build_arg_on_the_command_line_is_refused_too()
    {
        await StartAsync();

        var exit = await PushAsync("--build-arg", "NPM_TOKEN=abc123");

        Assert.Equal(ExitCodes.Error, exit);
        Assert.DoesNotContain("abc123", Everything);
        Assert.Empty(_docker.Calls);
    }

    [Fact]
    public async Task A_public_prefix_does_not_excuse_a_credential_and_the_message_says_why()
    {
        await StartAsync("\n[build.args]\nNEXT_PUBLIC_STRIPE_SECRET = \"x\"\n");

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("compiled into the code every visitor downloads", _err.ToString());
    }

    [Fact]
    public async Task The_override_flag_lets_a_credential_through_on_purpose()
    {
        await StartAsync("\n[build.args]\nNPM_TOKEN = \"abc123\"\n");

        var exit = await PushAsync("--allow-secret-build-arg");

        Assert.True(exit == ExitCodes.Success, Everything);
        Assert.Contains("NPM_TOKEN=abc123", Build().Arguments);
    }

    [Theory]
    [InlineData("NODE_ENV")]
    [InlineData("NEXT_PUBLIC_API_URL")]
    [InlineData("VITE_APP_TITLE")]
    [InlineData("BUILD_NUMBER")]
    public async Task Ordinary_build_args_are_never_blocked(string name)
    {
        await StartAsync($"\n[build.args]\n{name} = \"x\"\n");

        Assert.True(await PushAsync() == ExitCodes.Success, Everything);
    }

    [Fact]
    public async Task An_invalid_build_arg_name_is_refused()
    {
        await StartAsync();

        var exit = await PushAsync("--build-arg", "1BAD=x");

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("'1BAD' is not valid", _err.ToString());
        Assert.Empty(_docker.Calls);
    }

    // ---- the Dockerfile ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_dockerfile_named_in_awid_toml_is_built_with_dash_f()
    {
        await StartAsync("dockerfile = \"docker/Dockerfile.prod\"\n");
        Directory.CreateDirectory(Path.Combine(_work, "docker"));
        File.WriteAllText(Path.Combine(_work, "docker", "Dockerfile.prod"), "FROM scratch\n");

        var exit = await PushAsync();

        Assert.True(exit == ExitCodes.Success, Everything);
        var args = Build().Arguments.ToList();
        var f = args.IndexOf("-f");
        Assert.True(f > 0);
        Assert.Equal("docker/Dockerfile.prod", args[f + 1]);
        Assert.Equal(".", args[^1]);                                  // the build context is always the project folder
    }

    [Fact]
    public async Task A_dockerfile_that_does_not_exist_is_refused_before_the_build()
    {
        await StartAsync("dockerfile = \"Dockerfile.nope\"\n");

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("does not exist", _err.ToString());
        Assert.Empty(_docker.Calls);
        Assert.Empty(_gateway.Requests);
    }

    [Theory]
    [InlineData("../Dockerfile")]
    [InlineData("a/../../Dockerfile")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("c:/Windows/win.ini")]
    [InlineData("D:Dockerfile")]
    [InlineData("\\Windows\\win.ini")]
    [InlineData("\\\\server\\share\\Dockerfile")]
    public async Task A_dockerfile_outside_the_project_folder_is_refused(string path)
    {
        await StartAsync($"dockerfile = \"{path.Replace("\\", "\\\\")}\"\n");

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("inside the project folder", _err.ToString());
        Assert.Empty(_docker.Calls);
    }

    // ---- secrets in the build context ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Credential_files_in_the_build_context_are_warned_about_but_do_not_stop_the_push()
    {
        await StartAsync();
        File.WriteAllText(Path.Combine(_work, ".env"), "SECRET=1");
        File.WriteAllText(Path.Combine(_work, "server.pem"), "-----BEGIN-----");

        var exit = await PushAsync();

        Assert.True(exit == ExitCodes.Success, Everything);
        var warning = _err.ToString();
        Assert.Contains(".env", warning);
        Assert.Contains("server.pem", warning);
        Assert.Contains(".dockerignore", warning);
        Assert.DoesNotContain("SECRET=1", Everything);               // names only, never contents
    }

    [Fact]
    public async Task Files_a_dockerignore_keeps_out_of_the_context_are_not_warned_about()
    {
        await StartAsync();
        File.WriteAllText(Path.Combine(_work, ".env"), "SECRET=1");
        File.WriteAllText(Path.Combine(_work, ".dockerignore"), ".env*\n");

        var exit = await PushAsync();

        Assert.True(exit == ExitCodes.Success, Everything);
        Assert.DoesNotContain("look like credentials", _err.ToString());
    }
}
