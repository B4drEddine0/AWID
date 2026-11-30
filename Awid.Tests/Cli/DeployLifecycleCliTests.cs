using System.Text.Json;
using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Cli.Deploy;

namespace Awid.Tests.Cli;

/// <summary>
/// <c>awid deploy stop</c> and <c>awid deploy start</c> against a scripted Gateway: one request to the lifecycle endpoints (never a DELETE), the deployment named in awid.toml without an
/// id, the platform's refusals in its own words, an unconfirmed stop or start never repeated, and an older platform without the endpoints said plainly.
/// </summary>
public sealed class DeployLifecycleCliTests
{
    private const string Id = "dep-7";
    private const string Item = "/api/deploy/deployments/" + Id;

    private static string Dep(string status = "running", string? stoppedSince = null, string? stoppedBy = null) =>
        JsonSerializer.Serialize(new { deploymentId = Id, name = "app", publicUrl = "https://app.example.test", status, createdAt = "2026-11-20T10:00:00Z", stoppedSince, stoppedBy, envVarNames = Array.Empty<string>() });

    private static GatewayReply Problem(int status, string title, string? detail = null, string? outcome = null) => new(status, JsonSerializer.Serialize(new { title, detail, status, outcome }));

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _work = Path.Combine(Path.GetTempPath(), "awid-lifecycle-cli", Guid.NewGuid().ToString("N"));
        public FakeGateway Gateway { get; private set; } = null!;
        public StringWriter Out { get; } = new();
        public StringWriter Err { get; } = new();
        public string Everything => Out.ToString() + Err.ToString();
        private readonly Timeline _timeline = new();

        public static async Task<Rig> StartAsync(Func<GatewayRequest, GatewayReply?> deploy, bool toml = false)
        {
            var rig = new Rig();
            Directory.CreateDirectory(Path.Combine(rig._work, "cfg"));
            Directory.CreateDirectory(Path.Combine(rig._work, "tmp"));
            rig.Gateway = await FakeGateway.StartAsync(rig._timeline);
            rig.Gateway.Deploy = deploy;
            if (toml) File.WriteAllText(Path.Combine(rig._work, "awid.toml"), "name = \"app\"\n");
            return rig;
        }

        public Task<int> RunAsync(params string[] args)
        {
            var settings = new CliSettings(Path.Combine(_work, "cfg"), name => name == "AWID_TOKEN" ? "test-token" : null);
            var timing = new PushTiming(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(150));
            return new DeployCommand(Out, Err, settings, _work, new FakeDocker(_timeline), _ => null, Path.Combine(_work, "tmp"), timing)
                .RunAsync(CommandLine.Parse([.. args, "--gateway", Gateway.BaseUri.ToString()]), CancellationToken.None);
        }

        public IEnumerable<string> Calls => Gateway.Requests.Select(r => $"{r.Method} {r.Path}");

        public async ValueTask DisposeAsync()
        {
            await Gateway.DisposeAsync();
            try { Directory.Delete(_work, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Stop_sends_one_stop_with_the_csrf_header_never_a_delete_and_says_nothing_was_deleted()
    {
        await using var rig = await Rig.StartAsync(r => (r.Method, r.Path) switch
        {
            ("GET", Item) => new GatewayReply(200, Dep()),
            ("POST", Item + "/stop") => new GatewayReply(200, Dep("stopped", "2026-11-29T10:00:00Z", "owner")),
            _ => null,
        });

        var exit = await rig.RunAsync("stop", Id);

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.Equal([$"GET {Item}", $"POST {Item}/stop"], rig.Calls);
        Assert.True(rig.Gateway.Requests.Single(r => r.Method == "POST").HasCsrf);
        Assert.Contains("stopped", rig.Out.ToString());
        Assert.Contains("environment variables and address are kept", rig.Out.ToString());
        Assert.Contains($"awid deploy start {Id}", rig.Out.ToString());
    }

    [Fact]
    public async Task Without_an_id_stop_and_start_use_the_deployment_named_in_awid_toml()
    {
        var stopped = false;
        await using var rig = await Rig.StartAsync(r => (r.Method, r.Path) switch
        {
            ("GET", "/api/deploy/deployments") => new GatewayReply(200, $"[{Dep(stopped ? "stopped" : "running")}]"),
            ("GET", Item) => new GatewayReply(200, stopped ? Dep("stopped", "2026-11-29T10:00:00Z", "owner") : Dep()),
            ("POST", Item + "/stop") => (stopped = true) ? new GatewayReply(200, Dep("stopped", "2026-11-29T10:00:00Z", "owner")) : null,
            ("POST", Item + "/start") => new GatewayReply(200, Dep("starting")),
            _ => null,
        }, toml: true);

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("stop"));
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("start"));
        Assert.Equal(1, rig.Calls.Count(c => c == $"POST {Item}/stop"));
        Assert.Equal(1, rig.Calls.Count(c => c == $"POST {Item}/start"));
        Assert.Contains("started", rig.Out.ToString());
    }

    [Fact]
    public async Task Stopping_a_stopped_deployment_sends_nothing_and_a_pending_stop_is_said_as_such()
    {
        await using var stopped = await Rig.StartAsync(r => r.Method == "GET" ? new GatewayReply(200, Dep("stopped", "2026-11-29T10:00:00Z", "owner")) : null);
        Assert.Equal(ExitCodes.Success, await stopped.RunAsync("stop", Id));
        Assert.DoesNotContain(stopped.Calls, c => c.StartsWith("POST"));
        Assert.Contains("already stopped", stopped.Out.ToString());

        await using var pending = await Rig.StartAsync(r => (r.Method, r.Path) switch
        {
            ("GET", Item) => new GatewayReply(200, Dep()),
            ("POST", Item + "/stop") => new GatewayReply(202, "{\"deploymentId\":\"dep-7\",\"status\":\"stopping\"}"),
            _ => null,
        });
        Assert.Equal(ExitCodes.Success, await pending.RunAsync("stop", Id));
        Assert.Contains("being completed", pending.Out.ToString());
    }

    [Theory]
    [InlineData(409, "Deployment not stopped", "This deployment is not stopped. Use Restart to restart it.")]
    [InlineData(403, "Stopped by an administrator", "This deployment was stopped by an administrator and cannot be started by its owner. Contact support.")]
    [InlineData(502, "Start failed", "The image could not be pulled from the registry. The deployment is still stopped.")]
    [InlineData(403, "Account suspended", "Your account is suspended, so deployments cannot be created, changed or started.")]
    public async Task A_refused_start_says_the_platforms_reason_and_is_not_repeated(int status, string title, string detail)
    {
        await using var rig = await Rig.StartAsync(r => (r.Method, r.Path) switch
        {
            ("GET", Item) => new GatewayReply(200, Dep("stopped", "2026-11-29T10:00:00Z", "owner")),
            ("POST", Item + "/start") => Problem(status, title, detail),
            _ => null,
        });

        Assert.Equal(ExitCodes.Error, await rig.RunAsync("start", Id));
        Assert.Contains(detail, rig.Err.ToString());
        Assert.Equal(1, rig.Calls.Count(c => c.StartsWith("POST")));
    }

    [Fact]
    public async Task A_start_without_an_answer_is_not_sent_again_and_says_so()
    {
        await using var rig = await Rig.StartAsync(r => (r.Method, r.Path) switch
        {
            ("GET", Item) => new GatewayReply(200, Dep("stopped", "2026-11-29T10:00:00Z", "owner")),
            ("POST", Item + "/start") => new GatewayReply(504, ""),
            _ => null,
        });

        Assert.Equal(ExitCodes.Error, await rig.RunAsync("start", Id));
        Assert.Contains("will NOT be sent again", rig.Err.ToString());
        Assert.Equal(1, rig.Calls.Count(c => c.StartsWith("POST")));
    }

    [Fact]
    public async Task An_older_platform_without_stop_is_said_plainly_and_nothing_is_deleted()
    {
        await using var rig = await Rig.StartAsync(r => (r.Method, r.Path) switch
        {
            ("GET", Item) => new GatewayReply(200, Dep()),
            ("POST", Item + "/stop") => new GatewayReply(404, ""),
            _ => null,
        });

        Assert.Equal(ExitCodes.Error, await rig.RunAsync("stop", Id));
        Assert.Contains("does not support stopping and starting", rig.Err.ToString());
        Assert.DoesNotContain(rig.Calls, c => c.StartsWith("DELETE"));
    }

    [Fact]
    public async Task Status_shows_a_stopped_deployment_and_who_stopped_it()
    {
        await using var rig = await Rig.StartAsync(r => r.Method == "GET" ? new GatewayReply(200, Dep("stopped", "2026-11-29T10:00:00Z", "admin")) : null);
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("status", Id));
        Assert.Contains("Stopped since:", rig.Out.ToString());
        Assert.Contains("by an administrator", rig.Out.ToString());
        Assert.Contains("awid deploy start", rig.Out.ToString());
    }
}
