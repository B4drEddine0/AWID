using System.Text.Json;
using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Cli.Deploy;

namespace Awid.Tests.Cli.Init;

/// <summary>What 'awid deploy push' tells the platform about build-time variables: their NAMES, so the dashboard can show them, and never a value.</summary>
public sealed class DeployBuildVariableReportTests : IAsyncDisposable
{
    private const string TokenValue = "npm_SECRETVALUE_never_sent";
    private readonly string _work = Directory.CreateTempSubdirectory("awid-buildreport-").FullName;
    private readonly Timeline _timeline = new();
    private readonly FakeDocker _docker;
    private FakeGateway _gateway = null!;
    private readonly Dictionary<string, string> _shell = [];

    public DeployBuildVariableReportTests() => _docker = new FakeDocker(_timeline);

    private async Task StartAsync(string extraToml)
    {
        _gateway = await FakeGateway.StartAsync(_timeline);
        _docker.RepoDigestsJson = JsonSerializer.Serialize(new[] { $"{FakeGateway.Registry}/{_gateway.Namespace}/app@sha256:{new string('a', 64)}" });
        File.WriteAllText(Path.Combine(_work, "awid.toml"), $"name = \"app\"\nimage = \"{FakeGateway.Registry}/{_gateway.Namespace}/app\"\n{extraToml}");
        File.WriteAllText(Path.Combine(_work, "Dockerfile"), "FROM node\nRUN --mount=type=secret,id=NPM_TOKEN true\n");
    }

    private Task<int> PushAsync(params string[] extra)
    {
        var env = new Dictionary<string, string> { ["AWID_TOKEN"] = "test-token" };
        var settings = new CliSettings(Path.Combine(_work, "cfg"), name => env.GetValueOrDefault(name));
        return new DeployCommand(new StringWriter(), new StringWriter(), settings, _work, _docker, name => _shell.GetValueOrDefault(name), Path.Combine(_work, "tmp"), PushTiming.Default)
            .RunAsync(CommandLine.Parse(["push", "--gateway", _gateway.BaseUri.ToString(), .. extra]), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        if (_gateway is not null) await _gateway.DisposeAsync();
        try { Directory.Delete(_work, true); } catch (IOException) { }
    }

    [Fact]
    public async Task The_push_reports_the_names_of_build_arguments_and_secrets_and_never_a_value()
    {
        await StartAsync("build_secrets = [\"NPM_TOKEN\"]\n[build.args]\nNEXT_PUBLIC_API_URL = \"https://api.private-host.example\"\n");
        _shell["NPM_TOKEN"] = TokenValue;

        var exit = await PushAsync("--build-arg", "VITE_X=value-x");

        Assert.Equal(ExitCodes.Success, exit);
        var post = Assert.Single(_gateway.To("POST", "/api/deploy/deployments"));
        var build = JsonDocument.Parse(post.Body).RootElement.GetProperty("buildVariables");
        Assert.Equal(["NEXT_PUBLIC_API_URL", "VITE_X"], build.GetProperty("args").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["NPM_TOKEN"], build.GetProperty("secrets").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain(TokenValue, post.Body);
        Assert.DoesNotContain("private-host", post.Body);
        Assert.DoesNotContain("value-x", post.Body);
    }

    [Fact]
    public async Task A_push_without_build_variables_reports_empty_lists_so_an_old_record_is_cleared()
    {
        await StartAsync("");

        await PushAsync();

        var post = Assert.Single(_gateway.To("POST", "/api/deploy/deployments"));
        var build = JsonDocument.Parse(post.Body).RootElement.GetProperty("buildVariables");
        Assert.Empty(build.GetProperty("args").EnumerateArray());
        Assert.Empty(build.GetProperty("secrets").EnumerateArray());
    }
}
