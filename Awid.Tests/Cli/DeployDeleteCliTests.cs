using System.Net;
using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Cli.Deploy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Awid.Tests.Cli;

/// <summary>
/// Stage 1.3: the CLI against a Deploy API that answers a delete with 204 (confirmed) or 202 (recorded, pending), and the help text and examples that
/// must follow the server's image policy (platform ACR, digest, the user's own namespace). A fake server stands in for the gateway here; the same
/// answers through the REAL gateway proxy are in <c>DeployDeleteThroughGatewayTests</c>.
/// </summary>
public sealed class DeployDeleteCliTests : IDisposable
{
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "awid-tests-deletecli", Guid.NewGuid().ToString("N"));
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public void Dispose() { if (Directory.Exists(_configDir)) Directory.Delete(_configDir, recursive: true); }

    private static readonly string Digest = new('a', 64);

    private sealed class FakeDeployApi : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public string Url { get; }
        public List<string> Requests { get; } = [];

        public FakeDeployApi(Action<WebApplication, List<string>> map)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            _app = builder.Build();
            map(_app, Requests);
            _app.StartAsync().GetAwaiter().GetResult();
            Url = _app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
        }

        public static FakeDeployApi Delete(Func<IResult> answer) =>
            new((app, log) => app.MapDelete("/api/deploy/deployments/{id}", (string id) => { lock (log) log.Add($"DELETE {id}"); return answer(); }));

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    private Task<int> RunAsync(string gateway, params string[] args)
    {
        var env = new Dictionary<string, string> { ["AWID_TOKEN"] = "test-token" };
        var app = new CliApp(_out, _err, new CliSettings(_configDir, name => env.GetValueOrDefault(name)), openBrowser: _ => false);
        return app.RunAsync([.. args, "--gateway", gateway], CancellationToken.None);
    }

    // ---- 204 versus 202 -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_204_is_a_confirmed_deletion()
    {
        await using var api = FakeDeployApi.Delete(() => Results.NoContent());

        var code = await RunAsync(api.Url, "deploy", "delete", "abc123");

        Assert.Equal(ExitCodes.Success, code);
        Assert.Contains("Deployment deleted.", _out.ToString());
        Assert.DoesNotContain("pending", _out.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_202_is_a_pending_deletion_and_never_reported_as_deleted()
    {
        await using var api = FakeDeployApi.Delete(() => Results.Json(new { deploymentId = "abc123", status = "deleting" }, statusCode: 202));

        var code = await RunAsync(api.Url, "deploy", "delete", "abc123");

        Assert.Equal(ExitCodes.Success, code);                                          // the request was accepted ...
        var text = _out.ToString();
        Assert.DoesNotContain("Deployment deleted.", text);                              // ... and the output never claims it is done
        Assert.Contains("pending", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NOT yet deleted", text);
        Assert.Contains("awid deploy status abc123", text);                              // and says how to check
        Assert.Empty(_err.ToString());
    }

    [Fact]
    public async Task Repeating_a_pending_delete_asks_the_server_again_and_can_then_confirm()
    {
        var answers = new Queue<int>([202, 204]);
        await using var api = FakeDeployApi.Delete(() => Results.StatusCode(answers.Dequeue()));

        await RunAsync(api.Url, "deploy", "delete", "abc123");
        var first = _out.ToString();
        _out.GetStringBuilder().Clear();
        await RunAsync(api.Url, "deploy", "delete", "abc123");

        Assert.DoesNotContain("Deployment deleted.", first);
        Assert.Contains("Deployment deleted.", _out.ToString());
        Assert.Equal(2, api.Requests.Count);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(201)]
    [InlineData(205)]
    public async Task An_unexpected_success_status_is_never_reported_as_deleted(int status)
    {
        await using var api = FakeDeployApi.Delete(() => Results.StatusCode(status));

        var code = await RunAsync(api.Url, "deploy", "delete", "abc123");

        Assert.Equal(ExitCodes.Error, code);
        Assert.DoesNotContain("Deployment deleted.", _out.ToString());
        Assert.Contains("Unexpected response", _err.ToString());
    }

    [Fact]
    public async Task A_401_tells_the_user_to_sign_in_again()
    {
        await using var api = FakeDeployApi.Delete(() => Results.Unauthorized());
        Assert.Equal(ExitCodes.Error, await RunAsync(api.Url, "deploy", "delete", "abc123"));
        Assert.Contains("awid login", _err.ToString());
        Assert.DoesNotContain("Server returned", _err.ToString());
    }

    [Fact]
    public async Task A_429_says_to_wait()
    {
        await using var api = FakeDeployApi.Delete(() => Results.StatusCode(429));
        Assert.Equal(ExitCodes.Error, await RunAsync(api.Url, "deploy", "delete", "abc123"));
        Assert.Contains("Too many requests", _err.ToString());
    }

    [Fact]
    public async Task A_404_is_an_error()
    {
        await using var api = FakeDeployApi.Delete(() => Results.NotFound());
        Assert.Equal(ExitCodes.Error, await RunAsync(api.Url, "deploy", "delete", "nope"));
        Assert.Contains("not found", _err.ToString());
        Assert.DoesNotContain("Deployment deleted.", _out.ToString());
    }

    [Fact]
    public async Task A_server_error_is_an_error_not_a_deletion()
    {
        await using var api = FakeDeployApi.Delete(() => Results.Problem("The Runtime Manager is unavailable.", statusCode: 503));
        Assert.Equal(ExitCodes.Error, await RunAsync(api.Url, "deploy", "delete", "abc123"));
        Assert.DoesNotContain("Deployment deleted.", _out.ToString());
        Assert.Contains("503", _err.ToString());
    }

    // ---- the image policy lives on the server; the CLI follows it -------------------------------------------------------------------------

    [Fact]
    public async Task A_validation_refusal_from_the_server_is_shown_with_its_reasons()
    {
        await using var api = new FakeDeployApi((app, log) => app.MapPost("/api/deploy/deployments", () => Results.ValidationProblem(
            new Dictionary<string, string[]> { ["request"] = ["Images may only come from the registry registry.example.com (got 'ghcr.io').", "Image repository must sit under your own user ID namespace; another user's namespace is not allowed."] },
            title: "Invalid deployment request", statusCode: 400)));

        // The CLI does NOT second-guess the registry: the server's policy is the only authority.
        var code = await RunAsync(api.Url, "deploy", "create", "--name", "my-app", "--image", $"ghcr.io/alice/app@sha256:{Digest}");

        Assert.Equal(ExitCodes.Error, code);
        var error = _err.ToString();
        Assert.Contains("(400)", error);
        Assert.Contains("Images may only come from the registry registry.example.com", error);
        Assert.Contains("your own user ID namespace", error);
    }

    [Fact]
    public async Task A_tag_or_a_short_digest_is_refused_before_anything_is_sent()
    {
        await using var api = new FakeDeployApi((app, log) => app.MapPost("/api/deploy/deployments", () => { lock (log) log.Add("POST"); return Results.Created("/x", new { }); }));

        Assert.Equal(ExitCodes.Usage, await RunAsync(api.Url, "deploy", "create", "--name", "my-app", "--image", "r.azurecr.io/u/app:latest"));
        Assert.Equal(ExitCodes.Usage, await RunAsync(api.Url, "deploy", "create", "--name", "my-app", "--image", "r.azurecr.io/u/app@sha256:abc"));

        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task The_help_text_and_examples_follow_the_registry_and_namespace_policy()
    {
        var code = await new CliApp(_out, _err, new CliSettings(_configDir, _ => null), openBrowser: _ => false).RunAsync(["deploy", "--help"], CancellationToken.None);

        Assert.Equal(ExitCodes.Success, code);
        var help = _out.ToString();
        Assert.DoesNotContain("ghcr.io", help);
        Assert.DoesNotContain("azurecr", help);                                             // nor where the platform's own registry lives
        Assert.Contains("AWID managed registry", help);
        Assert.Contains("<your image path>/myapp@sha256:<64 hex digits>", help);
        Assert.Contains("HTTP 202", help);                                                  // and how a pending delete is shown
        Assert.Contains("HTTP 204", help);
    }

    [Fact]
    public void No_source_file_of_the_CLI_still_refers_to_ghcr()
    {
        foreach (var file in Directory.GetFiles(CliSourceDirectory(), "*.cs", SearchOption.AllDirectories))
            Assert.DoesNotContain("ghcr.io", File.ReadAllText(file));
    }

    private static string CliSourceDirectory([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(thisFile)!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Awid.slnx"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "Awid.Cli", "Deploy");
    }

    [Fact]
    public async Task An_old_placeholder_image_is_refused_before_anything_is_built()
    {
        var dir = Path.Combine(Path.GetTempPath(), "awid-init-ph-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // What 'awid deploy init' wrote before the image was chosen by the platform.
            File.WriteAllText(Path.Combine(dir, "awid.toml"), "name = \"my-app\"\nimage = \"YOUR_REGISTRY.azurecr.io/YOUR_USER_ID/my-app\"\n");
            var cmd = new DeployCommand(_out, _err, new CliSettings(_configDir, _ => null), dir);

            var push = await cmd.RunAsync(CommandLine.Parse(["push"]), CancellationToken.None);
            Assert.Equal(ExitCodes.Usage, push);
            Assert.Contains("placeholder", _err.ToString());
            Assert.Contains("Remove the 'image' line", _err.ToString());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData(null, "my-app", "reg.example.io/ns-1/my-app")]                           // no image: the platform decides everything
    [InlineData("", "my-app", "reg.example.io/ns-1/my-app")]
    [InlineData("other-repo", "my-app", "reg.example.io/ns-1/other-repo")]               // a short name: only the last part
    [InlineData("My-App", "my-app", "reg.example.io/ns-1/my-app")]                       // registries only take lower case
    [InlineData("reg.example.io/ns-1/kept", "my-app", "reg.example.io/ns-1/kept")]       // a full reference is used as it is (preflight checks it)
    public void The_push_image_comes_from_the_platform_registry_unless_awid_toml_gives_a_full_one(string? configured, string name, string expected)
    {
        var status = new RegistryStatus("reg.example.io", "ns-1", 60, "full", false, null, 10, 0);
        Assert.Equal(expected, DeployCommand.ResolvePushImage(configured, name, status));
    }

    [Fact]
    public void Without_a_platform_registry_a_push_needs_a_full_image()
    {
        Assert.Null(DeployCommand.ResolvePushImage(null, "my-app", null));
        Assert.Null(DeployCommand.ResolvePushImage("my-app", "my-app", null));
        Assert.Equal("ghcr.io/me/app", DeployCommand.ResolvePushImage("ghcr.io/me/app", "my-app", null));
    }
}
