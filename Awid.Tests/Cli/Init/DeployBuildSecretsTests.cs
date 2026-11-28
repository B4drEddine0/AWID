using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Cli.Deploy;

namespace Awid.Tests.Cli.Init;

/// <summary>BuildKit build secrets in 'awid deploy push': passed to docker by NAME (docker reads the value from its environment), never on a command line, never printed, and refused before any build when they cannot work.</summary>
public sealed class DeployBuildSecretsTests : IAsyncDisposable
{
    private const string TokenValue = "npm_SECRETVALUE_never_on_a_command_line";
    private readonly string _work = Directory.CreateTempSubdirectory("awid-buildsecrets-").FullName;
    private readonly Timeline _timeline = new();
    private readonly FakeDocker _docker;
    private FakeGateway _gateway = null!;
    private readonly StringWriter _out = new(), _err = new();
    private readonly Dictionary<string, string> _shell = [];

    public DeployBuildSecretsTests() => _docker = new FakeDocker(_timeline);

    private async Task StartAsync(string extraToml = "", string? dockerfile = "FROM node\nRUN --mount=type=secret,id=NPM_TOKEN npm ci\n")
    {
        _gateway = await FakeGateway.StartAsync(_timeline);
        _docker.RepoDigestsJson = System.Text.Json.JsonSerializer.Serialize(new[] { $"{FakeGateway.Registry}/{_gateway.Namespace}/app@sha256:{new string('a', 64)}" });
        File.WriteAllText(Path.Combine(_work, "awid.toml"), $"name = \"app\"\nimage = \"{FakeGateway.Registry}/{_gateway.Namespace}/app\"\n{extraToml}");
        if (dockerfile is not null) File.WriteAllText(Path.Combine(_work, "Dockerfile"), dockerfile);
    }

    private Task<int> PushAsync(params string[] extra)
    {
        var env = new Dictionary<string, string> { ["AWID_TOKEN"] = "test-token" };
        var settings = new CliSettings(Path.Combine(_work, "cfg"), name => env.GetValueOrDefault(name));
        return new DeployCommand(_out, _err, settings, _work, _docker, name => _shell.GetValueOrDefault(name), Path.Combine(_work, "tmp"), PushTiming.Default)
            .RunAsync(CommandLine.Parse(["push", "--gateway", _gateway.BaseUri.ToString(), .. extra]), CancellationToken.None);
    }

    private string Everything => _out.ToString() + _err.ToString();

    public async ValueTask DisposeAsync()
    {
        if (_gateway is not null) await _gateway.DisposeAsync();
        try { Directory.Delete(_work, true); } catch (IOException) { }
    }

    [Fact]
    public async Task A_build_secret_is_passed_by_name_and_its_value_is_never_on_the_command_line_or_printed()
    {
        await StartAsync("build_secrets = [\"NPM_TOKEN\"]\n");
        _shell["NPM_TOKEN"] = TokenValue;

        var exit = await PushAsync();

        Assert.True(exit == ExitCodes.Success, Everything);
        var args = Assert.Single(_docker.Verb("build")).Arguments;
        Assert.Equal("id=NPM_TOKEN,env=NPM_TOKEN", args[args.ToList().IndexOf("--secret") + 1]);
        Assert.DoesNotContain(args, a => a.Contains(TokenValue));
        Assert.DoesNotContain(TokenValue, Everything);
        Assert.DoesNotContain("--build-arg", args);
    }

    [Fact]
    public async Task A_command_line_build_secret_works_too_and_a_duplicate_is_passed_once()
    {
        await StartAsync("build_secrets = [\"NPM_TOKEN\"]\n", "FROM node\nRUN --mount=type=secret,id=NPM_TOKEN --mount=type=secret,id=OTHER_TOKEN true\n");
        _shell["NPM_TOKEN"] = "a"; _shell["OTHER_TOKEN"] = "b";

        await PushAsync("--build-secret", "OTHER_TOKEN", "--build-secret", "NPM_TOKEN");

        Assert.Equal(2, Assert.Single(_docker.Verb("build")).Arguments.Count(a => a == "--secret"));
    }

    [Fact]
    public async Task A_build_secret_that_is_not_set_stops_the_push_before_any_build_and_says_only_its_name()
    {
        await StartAsync("build_secrets = [\"NPM_TOKEN\"]\n");

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Empty(_docker.Verb("build"));
        Assert.Contains("'NPM_TOKEN' is not set in this shell", _err.ToString());
        Assert.Empty(_gateway.Requests);
    }

    [Fact]
    public async Task A_Dockerfile_that_never_mounts_the_secret_is_said_before_the_build()
    {
        await StartAsync("build_secrets = [\"NPM_TOKEN\"]\n", "FROM node\nRUN npm ci\n");
        _shell["NPM_TOKEN"] = TokenValue;

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Empty(_docker.Verb("build"));
        Assert.Contains("never mounts the build secret 'NPM_TOKEN'", _err.ToString());
        Assert.DoesNotContain(TokenValue, Everything);
    }

    [Fact]
    public async Task A_name_cannot_be_both_a_build_secret_and_a_build_argument()
    {
        await StartAsync("build_secrets = [\"NPM_TOKEN\"]\n[build.args]\nNPM_TOKEN = \"1\"\n");
        _shell["NPM_TOKEN"] = "v";

        var exit = await PushAsync("--allow-secret-build-arg");

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("both a build argument and a build secret", _err.ToString());
        Assert.Empty(_docker.Verb("build"));
    }

    [Fact]
    public async Task An_invalid_build_secret_name_is_refused()
    {
        await StartAsync();

        Assert.Equal(ExitCodes.Error, await PushAsync("--build-secret", "1bad"));
        Assert.Empty(_docker.Verb("build"));
    }

    [Fact]
    public async Task Without_build_secrets_the_build_command_is_exactly_what_it_was()
    {
        await StartAsync();

        await PushAsync();

        Assert.DoesNotContain("--secret", Assert.Single(_docker.Verb("build")).Arguments);
    }
}
