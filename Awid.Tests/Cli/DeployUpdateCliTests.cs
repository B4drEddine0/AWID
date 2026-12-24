using System.Text.Json;
using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Cli.Deploy;

namespace Awid.Tests.Cli;

/// <summary>
/// <c>awid deploy push</c> as a create-or-update and <c>awid deploy status</c> without an id, against a scripted Gateway and a scripted docker: the first push creates, later pushes
/// update THE deployment of that name (same id and URL), an ambiguous or unreadable answer never creates anything, and an update whose outcome the CLI did not see (a timeout, a dropped
/// connection, a 504) is never sent twice - the CLI reads the deployment's status until it can say what became of it, or says plainly that it cannot yet.
/// </summary>
public sealed partial class DeployUpdateCliTests
{
    private const string List = "/api/deploy/deployments";
    private const string Item = "/api/deploy/deployments/dep-9";

    private static readonly DateTimeOffset Before = new(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset After = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Short waits: the real ones are seconds and minutes.</summary>
    private static PushTiming Fast(TimeSpan? updateRequest = null, TimeSpan? pollFor = null) =>
        new(updateRequest ?? TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(20), pollFor ?? TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(150));

    private static string Dep(string id = "dep-9", string name = "app", string status = "running", DateTimeOffset? updatedAt = null, string? lastError = null, string url = "https://app.example.test", string[]? envVarNames = null) =>
        // The platform always lists the NAMES of a deployment's variables (none: an empty list), which is how a push knows what an [env] section would remove.
        JsonSerializer.Serialize(new { deploymentId = id, name, publicUrl = url, status, createdAt = Before, updatedAt, lastError, envVarNames = envVarNames ?? [] });

    private static GatewayReply Ok(string json) => new(200, json);

    private static GatewayReply Problem(int status, string title, string? detail = null, string? outcome = null) =>
        new(status, JsonSerializer.Serialize(new { title, detail, status, outcome }));

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _work = Path.Combine(Path.GetTempPath(), "awid-update-cli", Guid.NewGuid().ToString("N"));
        private readonly string _configDir;
        private readonly string _tempRoot;
        private int _lists, _puts, _gets, _posts;

        public Timeline Timeline { get; } = new();
        public FakeDocker Docker { get; }
        public FakeGateway Gateway { get; private set; } = null!;
        public StringWriter Out { get; } = new();
        public StringWriter Err { get; } = new();
        public string Everything => Out.ToString() + Err.ToString();

        public Rig()
        {
            Docker = new FakeDocker(Timeline);
            _configDir = Path.Combine(_work, "cfg");
            _tempRoot = Path.Combine(_work, "tmp");
            Directory.CreateDirectory(_configDir);
            Directory.CreateDirectory(_tempRoot);
        }

        public static async Task<Rig> StartAsync(string name = "app", string extraToml = "", bool writeToml = true)
        {
            var rig = new Rig();
            rig.Gateway = await FakeGateway.StartAsync(rig.Timeline);
            rig.Docker.RepoDigestsJson = JsonSerializer.Serialize(new[] { $"{FakeGateway.Registry}/{rig.Gateway.Namespace}/app@sha256:{new string('a', 64)}" });
            if (writeToml)
                File.WriteAllText(Path.Combine(rig._work, "awid.toml"), $"name = \"{name}\"\nimage = \"{FakeGateway.Registry}/{rig.Gateway.Namespace}/app\"\nport = 9090\nmemory = 384\n{extraToml}");
            return rig;
        }

        public string Digest => $"{FakeGateway.Registry}/{Gateway.Namespace}/app@sha256:{new string('a', 64)}";

        public string Work => _work;

        public int Lists => _lists;
        public IEnumerable<GatewayRequest> Puts => Gateway.To("PUT", Item);
        public IEnumerable<GatewayRequest> Posts => Gateway.To("POST", List);
        public IEnumerable<GatewayRequest> Polls => Gateway.To("GET", Item).Where(r => !r.Path.EndsWith("/build-variables", StringComparison.Ordinal));
        public IEnumerable<DockerCall> Builds => Docker.Verb("build");

        /// <summary>Scripts the deployment endpoints by the n-th (1-based) call of each kind; anything not scripted keeps the default.</summary>
        public void Script(Func<int, GatewayReply>? list = null, Func<int, GatewayReply>? post = null, Func<int, GatewayReply>? put = null, Func<int, GatewayReply>? get = null)
        {
            Gateway.Deploy = r => (r.Method, r.Path) switch
            {
                ("GET", List) when list is not null => list(Interlocked.Increment(ref _lists)),
                ("POST", List) when post is not null => post(Interlocked.Increment(ref _posts)),
                ("PUT", Item) when put is not null => put(Interlocked.Increment(ref _puts)),
                ("GET", Item) when get is not null => get(Interlocked.Increment(ref _gets)),
                _ => null,
            };
        }

        private CliSettings Settings(bool token)
        {
            var env = new Dictionary<string, string>();
            if (token) env["AWID_TOKEN"] = "test-token";
            return new CliSettings(_configDir, name => env.GetValueOrDefault(name));
        }

        public Task<int> PushAsync(PushTiming? timing = null, CancellationToken ct = default, bool token = true) =>
            new DeployCommand(Out, Err, Settings(token), _work, Docker, _ => null, _tempRoot, timing ?? Fast())
                .RunAsync(CommandLine.Parse(["push", "--gateway", Gateway.BaseUri.ToString()]), ct);

        public Task<int> StatusAsync(params string[] args) =>
            new DeployCommand(Out, Err, Settings(true), _work, Docker, _ => null, _tempRoot, Fast())
                .RunAsync(CommandLine.Parse(["status", "--gateway", Gateway.BaseUri.ToString(), .. args]), CancellationToken.None);

        /// <summary>Any <c>awid deploy</c> subcommand against this gateway, or against another address (<paramref name="gatewayUrl"/>).</summary>
        public Task<int> RunAsync(string[] args, PushTiming? timing = null, CancellationToken ct = default, string? gatewayUrl = null) =>
            new DeployCommand(Out, Err, Settings(true), _work, Docker, _ => null, _tempRoot, timing ?? Fast())
                .RunAsync(CommandLine.Parse([.. args, "--gateway", gatewayUrl ?? Gateway.BaseUri.ToString()]), ct);

        public void DeleteToml() => File.Delete(Path.Combine(_work, "awid.toml"));

        public async ValueTask DisposeAsync()
        {
            await Gateway.DisposeAsync();
            try { Directory.Delete(_work, recursive: true); } catch (IOException) { /* a temp folder */ }
        }
    }

    private static JsonElement BodyOf(GatewayRequest request) => JsonDocument.Parse(request.Body).RootElement;

    // ---- the first push creates, later pushes update the same deployment -------------------------------------------------------------------

    [Fact]
    public async Task The_first_push_creates_the_deployment_and_looks_for_it_before_building()
    {
        await using var rig = await Rig.StartAsync();

        var exit = await rig.PushAsync();

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        var post = Assert.Single(rig.Posts);
        Assert.Equal(("app", rig.Digest, 9090, 384), (BodyOf(post).GetProperty("name").GetString(), BodyOf(post).GetProperty("imageRef").GetString(), BodyOf(post).GetProperty("port").GetInt32(), BodyOf(post).GetProperty("memoryMb").GetInt32()));
        Assert.Empty(rig.Gateway.To("PUT", List));
        Assert.Contains("No deployment named 'app' yet: this push creates it.", rig.Out.ToString());
        Assert.Contains("Deployment created!", rig.Out.ToString());
        Assert.True(rig.Timeline.IndexOf("gateway GET /api/deploy/deployments") < rig.Timeline.IndexOf("docker build"));   // an ambiguous name must not cost a build
        Assert.Equal("Bearer test-token", post.Authorization);
        Assert.True(post.HasCsrf);
    }

    [Fact]
    public async Task A_later_push_updates_the_existing_deployment_in_place_with_the_same_id_and_url_and_creates_nothing()
    {
        await using var rig = await Rig.StartAsync(extraToml: "[env]\nMODE = \"new\"\n");
        rig.Script(list: _ => Ok($"[{Dep(updatedAt: Before)}]"), put: _ => Ok(Dep(status: "starting", updatedAt: After)));

        var exit = await rig.PushAsync();

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.Empty(rig.Posts);                                                                 // never a second deployment
        var put = Assert.Single(rig.Puts);
        var body = BodyOf(put);
        Assert.Equal(("app", rig.Digest, 9090, 384, "new"), (body.GetProperty("name").GetString(), body.GetProperty("imageRef").GetString(), body.GetProperty("port").GetInt32(), body.GetProperty("memoryMb").GetInt32(), body.GetProperty("envVars").GetProperty("MODE").GetString()));
        Assert.Equal("Bearer test-token", put.Authorization);
        Assert.True(put.HasCsrf);
        var text = rig.Out.ToString();
        Assert.Contains("Deployment 'app' exists (dep-9): this push updates it in place (same id and URL).", text);
        Assert.Contains("Deployment updated!", text);
        Assert.Contains("ID:     dep-9", text);
        Assert.Contains("URL:    https://app.example.test", text);
        Assert.DoesNotContain("created", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Two_pushes_in_a_row_create_once_and_then_update_the_deployment_the_first_one_made()
    {
        await using var rig = await Rig.StartAsync();
        var created = false;
        rig.Script(
            list: _ => Ok(created ? $"[{Dep(id: "dep-1", status: "running", updatedAt: null, url: "https://app.example.test")}]" : "[]"),
            post: _ => { created = true; return new GatewayReply(201, Dep(id: "dep-1", status: "starting")); });
        rig.Gateway.Deploy = Chain(rig.Gateway.Deploy!, r => r is { Method: "PUT", Path: "/api/deploy/deployments/dep-1" } ? Ok(Dep(id: "dep-1", status: "starting", updatedAt: After)) : null);

        var first = await rig.PushAsync();
        var second = await rig.PushAsync();

        Assert.Equal((ExitCodes.Success, ExitCodes.Success), (first, second));
        Assert.Single(rig.Posts);
        var put = Assert.Single(rig.Gateway.To("PUT", "/api/deploy/deployments/dep-1"));        // the id the first push was given
        Assert.Equal("app", BodyOf(put).GetProperty("name").GetString());
        Assert.Equal(2, rig.Out.ToString().Split("ID:     dep-1").Length - 1);                      // both runs report the same id
    }

    private static Func<GatewayRequest, GatewayReply?> Chain(Func<GatewayRequest, GatewayReply?> first, Func<GatewayRequest, GatewayReply?> second) => r => first(r) ?? second(r);

    // ---- never a duplicate, never a guess --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_deployments_of_the_same_name_stop_the_push_before_the_build_and_create_and_update_nothing()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep(id: "dep-a")},{Dep(id: "dep-b")}]"));

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("2 deployments are named 'app': dep-a, dep-b", rig.Err.ToString());
        Assert.Empty(rig.Builds);
        Assert.Empty(rig.Posts);
        Assert.Empty(rig.Gateway.To("PUT", "/api/deploy/deployments/"));
        Assert.Empty(rig.Gateway.To("POST", "/api/registry/credentials"));                      // not even a registry credential was issued
    }

    [Fact]
    public async Task A_name_that_becomes_ambiguous_during_the_build_is_noticed_and_nothing_is_created()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: n => Ok(n == 1 ? "[]" : $"[{Dep(id: "dep-a")},{Dep(id: "dep-b")}]"));   // another push created a second one while this one built

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("dep-a, dep-b", rig.Err.ToString());
        Assert.Empty(rig.Posts);
        Assert.Empty(rig.Gateway.To("PUT", "/api/deploy/deployments/"));
    }

    [Fact]
    public async Task A_lookup_that_fails_is_not_read_as_no_such_deployment_nothing_is_created()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Problem(503, "Runtime unavailable"));

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("Runtime unavailable", rig.Err.ToString());
        Assert.Empty(rig.Builds);                                                                // found out before the build
        Assert.Empty(rig.Posts);

        // ... and when it fails AFTER the build, the pushed image is not lost and still nothing is created.
        await using var late = await Rig.StartAsync();
        late.Script(list: n => n == 1 ? Ok("[]") : Problem(503, "Runtime unavailable"));
        Assert.Equal(ExitCodes.Error, await late.PushAsync());
        Assert.Empty(late.Posts);
        Assert.Matches(@"The image was pushed \([a-z0-9-]+@sha256:[0-9a-f]{64}\)", late.Err.ToString());
    }

    [Fact]
    public async Task An_unreachable_platform_during_the_lookup_creates_nothing_and_says_so()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => new GatewayReply(200, Abort: true));

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("Nothing was created", rig.Err.ToString());
        Assert.Empty(rig.Posts);
        Assert.Empty(rig.Builds);
    }

    [Fact]
    public async Task An_answer_to_the_lookup_that_cannot_be_read_is_an_error_not_a_crash_and_not_a_reason_to_create()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok("{\"this\":\"is not a list\"}"));

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("could not be read", rig.Err.ToString());
        Assert.Contains("Nothing was created", rig.Err.ToString());
        Assert.Empty(rig.Builds);
        Assert.Empty(rig.Posts);

        Assert.Equal(ExitCodes.Error, await rig.StatusAsync());                                   // and the same for status
        Assert.Contains("could not be read", rig.Err.ToString());
    }

    [Fact]
    public async Task A_status_answer_that_cannot_be_read_while_waiting_is_retried_like_any_other_failure()
    {
        await using var rig = await Rig.StartAsync();
        ScriptNoAnswer(rig, "gateway-504", n => n == 1 ? Ok("not json at all") : Ok(Dep(status: "starting", updatedAt: After)));

        var exit = await rig.PushAsync();

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.Contains("the platform's answer could not be read", rig.Out.ToString());
        Assert.Single(rig.Puts);
    }

    [Fact]
    public async Task A_deployment_that_is_already_being_updated_is_not_pushed_to_nothing_is_built_or_sent()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep(status: "updating")}]"));

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("already in progress", rig.Err.ToString());
        Assert.Empty(rig.Builds);
        Assert.Empty(rig.Puts);
    }

    // ---- the name ----------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("My-App")]
    [InlineData("my_app")]
    [InlineData("ab")]
    public async Task A_name_the_platform_would_not_accept_is_refused_before_anything_happens(string name)
    {
        await using var rig = await Rig.StartAsync(name: name);

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("cannot be changed later", rig.Err.ToString());
        Assert.Empty(rig.Gateway.Requests);                                                      // not even a lookup
        Assert.Empty(rig.Docker.Calls);
    }

    [Fact]
    public async Task A_platform_answer_for_another_deployment_is_not_reported_as_success()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep(updatedAt: Before)}]"), put: _ => Ok(Dep(id: "dep-OTHER", name: "other-app", status: "starting", updatedAt: After)));

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("different deployment", rig.Err.ToString());
        Assert.DoesNotContain("Deployment updated!", rig.Out.ToString());
    }

    [Fact]
    public async Task A_name_the_platform_says_does_not_belong_to_the_deployment_is_reported_with_its_reason_and_never_falls_back_to_creating()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(
            list: _ => Ok($"[{Dep()}]"),
            put: _ => new GatewayReply(400, JsonSerializer.Serialize(new { title = "Invalid deployment request", status = 400, errors = new { name = new[] { "The name of a deployment cannot be changed (it is 'app'). Create a new deployment to use another name." } } })));

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("cannot be changed", rig.Err.ToString());
        Assert.Single(rig.Puts);
        Assert.Empty(rig.Posts);
    }

    // ---- definite refusals: said, not retried, not polled ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(409, "Update in progress", "Another update of this deployment is still in progress. Check its status and try again.", "still in progress")]
    [InlineData(409, "Deployment still starting", "This deployment is still being created. Try again in a moment.", "still being created")]
    [InlineData(409, "Deployment deleted", "This deployment has been deleted or is being deleted.", "deleted")]
    [InlineData(422, "Update refused", "The image declares VOLUME (/data). Your previous version was restored and is running.", "previous version was restored")]
    [InlineData(502, "Image pull failed", "The image could not be pulled. Your previous version was restored and is running.", "previous version was restored")]
    [InlineData(503, "Runtime unavailable", "The runtime cannot take this update right now. Your deployment was not changed.", "was not changed")]
    [InlineData(500, "Update failed", "The update failed. Your previous version was restored and is running.", "previous version was restored")]
    [InlineData(400, "Invalid deployment request", "bad", "bad")]
    public async Task A_definite_refusal_is_reported_once_with_its_reason_and_not_confirmed_by_polling(int status, string title, string detail, string expected)
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep()}]"), put: _ => Problem(status, title, detail));

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains(expected, rig.Err.ToString());
        Assert.Single(rig.Puts);
        Assert.Empty(rig.Polls);                                                                 // a clear answer needs no confirmation
        Assert.Empty(rig.Posts);
    }

    [Fact]
    public async Task Too_many_requests_is_said_plainly()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep()}]"), put: _ => new GatewayReply(429, "Deployment update rate limit exceeded."));

        Assert.Equal(ExitCodes.Error, await rig.PushAsync());
        Assert.Contains("Too many requests", rig.Err.ToString());
        Assert.Single(rig.Puts);
        Assert.Empty(rig.Polls);
    }

    // ---- authentication ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Without_a_token_nothing_is_built_or_sent()
    {
        await using var rig = await Rig.StartAsync();

        var exit = await rig.PushAsync(token: false);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("Not logged in", rig.Err.ToString());
        Assert.Empty(rig.Gateway.Requests);
        Assert.Empty(rig.Docker.Calls);
    }

    [Fact]
    public async Task A_token_the_platform_rejects_at_the_lookup_says_how_to_sign_in_and_nothing_is_built()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => new GatewayReply(401));

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("awid login", rig.Err.ToString());
        Assert.Empty(rig.Builds);
        Assert.Empty(rig.Posts);
    }

    [Fact]
    public async Task A_token_that_expires_during_the_build_is_reported_at_the_update_which_is_not_repeated_or_polled()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep()}]"), put: _ => new GatewayReply(401));

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("awid login", rig.Err.ToString());
        Assert.Single(rig.Puts);
        Assert.Empty(rig.Polls);
    }

    [Fact]
    public async Task An_unverified_email_is_explained()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep()}]"), put: _ => new GatewayReply(403, JsonSerializer.Serialize(new { title = "Please verify your email address before deploying.", status = 403, extensions = new { code = "EMAIL_NOT_VERIFIED" } })));

        Assert.Equal(ExitCodes.Error, await rig.PushAsync());
        Assert.Contains("email address is not verified", rig.Err.ToString());
    }

    // ---- an update whose outcome the CLI did not see: never sent twice, confirmed by status --------------------------------------------------

    public static TheoryData<string> NoAnswer => new() { "cli-timeout", "gateway-504", "gateway-503-unknown", "dropped-connection", "empty-502", "did-not-finish", "cloudflare-524", "cloudflare-522", "html-502", "cloudflare-524-text", "cloudflare-523-json" };

    private static void ScriptNoAnswer(Rig rig, string how, Func<int, GatewayReply> polls)
    {
        rig.Script(
            list: _ => Ok($"[{Dep(updatedAt: Before)}]"),
            put: _ => how switch
            {
                "cli-timeout" => new GatewayReply(200, Dep(status: "starting", updatedAt: After), Delay: TimeSpan.FromSeconds(5)),   // longer than the CLI's wait
                "gateway-504" => Problem(504, "The update is taking longer than expected", "The update was sent and is still being applied.", outcome: "unknown"),
                "gateway-503-unknown" => Problem(503, "The Deploy API could not be reached", "The update may or may not have been applied.", outcome: "unknown"),
                "dropped-connection" => new GatewayReply(200, Abort: true),
                "empty-502" => new GatewayReply(502),
                // The public edge (Cloudflare) answers in HTML when the origin outlived its 125-second wait (524) or could not be reached (522): not a problem document, and not an answer about the update.
                "cloudflare-524" => new GatewayReply(524, "<!DOCTYPE html><html><head><title>awid.dev | 524: A timeout occurred</title></head><body>A timeout occurred</body></html>"),
                "cloudflare-522" => new GatewayReply(522, "<!DOCTYPE html><html><head><title>Connection timed out</title></head><body>Error code 522</body></html>"),
                "html-502" => new GatewayReply(502, "<html><body><h1>502 Bad Gateway</h1></body></html>"),
                // Cloudflare's short text and a JSON error body: still not an answer from the Deploy API, which never sends 52x.
                "cloudflare-524-text" => new GatewayReply(524, "error code: 524"),
                "cloudflare-523-json" => new GatewayReply(523, "{\"title\":\"Origin is unreachable\",\"status\":523,\"detail\":\"Cloudflare could not reach the origin\"}"),
                _ => Problem(500, "Update did not finish", "The update did not finish. The previous version is being restored automatically; check the deployment's status."),
            },
            get: polls);
    }

    private static PushTiming TimingFor(string how) => Fast(updateRequest: how == "cli-timeout" ? TimeSpan.FromMilliseconds(300) : null);

    [Theory]
    [MemberData(nameof(NoAnswer))]
    public async Task When_there_is_no_answer_the_update_is_not_repeated_and_its_application_is_confirmed_by_the_status(string how)
    {
        await using var rig = await Rig.StartAsync();
        ScriptNoAnswer(rig, how, n => Ok(n <= 2 ? Dep(status: "updating", updatedAt: Before) : Dep(status: "starting", updatedAt: After)));

        var exit = await rig.PushAsync(TimingFor(how));

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.Single(rig.Puts);                                                                 // NEVER sent twice
        Assert.Empty(rig.Posts);
        Assert.True(rig.Polls.Count() >= 3);
        var text = rig.Out.ToString();
        Assert.Contains("will NOT be sent again", text);
        Assert.Contains("still applying the update", text);
        Assert.Contains("Update confirmed: the new version was applied.", text);
        Assert.Contains("ID:     dep-9", text);
    }

    [Theory]
    [MemberData(nameof(NoAnswer))]
    public async Task When_there_is_no_answer_and_the_update_turns_out_to_have_been_rolled_back_it_says_so_and_does_not_send_it_again(string how)
    {
        await using var rig = await Rig.StartAsync();
        ScriptNoAnswer(rig, how, n => Ok(n <= 1
            ? Dep(status: "updating", updatedAt: Before)
            : Dep(status: "starting", updatedAt: Before, lastError: "The update failed (the image declares VOLUME); the previous version was restored.")));

        var exit = await rig.PushAsync(TimingFor(how));

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Single(rig.Puts);
        var err = rig.Err.ToString();
        Assert.Contains("did NOT take effect", err);
        Assert.Contains("the previous version of 'app' is still the one deployed", err);
        Assert.Contains("the image declares VOLUME", err);                                       // why, from the platform
        Assert.DoesNotContain("Update confirmed", rig.Out.ToString());
    }

    [Fact]
    public async Task An_update_that_is_still_running_when_the_cli_stops_waiting_is_reported_as_not_confirmed_with_what_to_do()
    {
        await using var rig = await Rig.StartAsync();
        ScriptNoAnswer(rig, "gateway-504", _ => Ok(Dep(status: "updating", updatedAt: Before)));

        var exit = await rig.PushAsync(Fast(pollFor: TimeSpan.FromMilliseconds(400)));

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Single(rig.Puts);
        var err = rig.Err.ToString();
        Assert.Contains("Could not confirm the outcome", err);
        Assert.Contains("still being updated", err);
        Assert.Contains("Do NOT push again until the status no longer says 'updating'", err);
        Assert.Contains("awid deploy status", err);
        Assert.DoesNotContain("did NOT take effect", err);                                        // it does not claim a failure either
        Assert.DoesNotContain("Update confirmed", rig.Out.ToString());
    }

    [Fact]
    public async Task A_status_that_cannot_be_read_for_the_whole_wait_is_reported_as_not_confirmed_not_as_failed()
    {
        await using var rig = await Rig.StartAsync();
        ScriptNoAnswer(rig, "gateway-504", _ => new GatewayReply(200, Abort: true));

        var exit = await rig.PushAsync(Fast(pollFor: TimeSpan.FromMilliseconds(400)));

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Single(rig.Puts);
        Assert.Contains("Could not confirm the outcome: could not reach the platform", rig.Err.ToString());
        Assert.Contains("Do NOT push again", rig.Err.ToString());
    }

    [Fact]
    public async Task A_status_that_fails_briefly_while_waiting_is_retried_and_the_outcome_is_still_confirmed()
    {
        await using var rig = await Rig.StartAsync();
        ScriptNoAnswer(rig, "gateway-504", n => n <= 2 ? new GatewayReply(200, Abort: true) : Ok(Dep(status: "starting", updatedAt: After)));

        var exit = await rig.PushAsync();

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.Single(rig.Puts);
        Assert.Contains("could not reach the platform", rig.Out.ToString());
        Assert.Contains("Update confirmed", rig.Out.ToString());
    }

    [Fact]
    public async Task A_token_that_stops_working_while_waiting_ends_the_wait_and_says_the_outcome_is_not_confirmed()
    {
        await using var rig = await Rig.StartAsync();
        ScriptNoAnswer(rig, "gateway-504", n => n == 1 ? Ok(Dep(status: "updating", updatedAt: Before)) : new GatewayReply(401));

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Equal(2, rig.Polls.Count());                                                      // no more polling once the platform says no
        var err = rig.Err.ToString();
        Assert.Contains("awid login", err);
        Assert.Contains("NOT confirmed", err);
        Assert.Contains("Do not push again until 'awid deploy status' no longer shows 'updating'", err);
        Assert.Single(rig.Puts);
    }

    [Fact]
    public async Task A_deployment_deleted_while_the_update_was_being_confirmed_is_reported()
    {
        await using var rig = await Rig.StartAsync();
        ScriptNoAnswer(rig, "gateway-504", n => n == 1 ? Ok(Dep(status: "updating", updatedAt: Before)) : new GatewayReply(404));

        Assert.Equal(ExitCodes.Error, await rig.PushAsync());

        Assert.Contains("no longer exists", rig.Err.ToString());
        Assert.Single(rig.Puts);
    }

    [Fact]
    public async Task Ctrl_C_while_the_update_is_in_flight_says_it_may_still_run_and_is_not_repeated_or_polled()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep(updatedAt: Before)}]"), put: _ => new GatewayReply(200, Dep(status: "starting", updatedAt: After), Delay: TimeSpan.FromSeconds(30)));
        using var cts = new CancellationTokenSource();

        var push = rig.PushAsync(ct: cts.Token);
        await UntilAsync(() => rig.Puts.Any());
        cts.Cancel();
        var exit = await push;

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("may still be running", rig.Err.ToString());
        Assert.Contains("will not be sent again", rig.Err.ToString());
        Assert.Single(rig.Puts);
        Assert.Empty(rig.Polls);
    }

    [Fact]
    public async Task Ctrl_C_while_waiting_for_the_outcome_stops_waiting_and_says_the_update_may_still_run()
    {
        await using var rig = await Rig.StartAsync();
        ScriptNoAnswer(rig, "gateway-504", _ => Ok(Dep(status: "updating", updatedAt: Before)));
        using var cts = new CancellationTokenSource();

        var push = rig.PushAsync(Fast(pollFor: TimeSpan.FromSeconds(30)), cts.Token);
        await UntilAsync(() => rig.Polls.Any());
        cts.Cancel();
        var exit = await push;

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("Stopped waiting. The update may still be running", rig.Err.ToString());
        Assert.Single(rig.Puts);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), "the condition was not reached in time");
    }

    // ---- awid deploy status ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Status_without_an_id_resolves_the_deployment_from_awid_toml()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep(id: "dep-other", name: "other")},{Dep(updatedAt: After)}]"), get: _ => Ok(Dep(updatedAt: After)));

        var exit = await rig.StatusAsync();

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        var text = rig.Out.ToString();
        Assert.Contains("ID:            dep-9", text);
        Assert.Contains("Name:          app", text);
        Assert.Contains("URL:           https://app.example.test", text);
        Assert.Contains("Status:        running", text);
        Assert.Contains("Updated:       2026-11-24", text);
        Assert.Single(rig.Polls);                                                                // it read THE one it resolved
        Assert.Empty(rig.Docker.Calls);                                                          // status never touches docker or the registry
        Assert.Empty(rig.Gateway.To("GET", "/api/registry"));
    }

    [Fact]
    public async Task Status_with_an_explicit_id_still_works_with_no_awid_toml_and_no_lookup()
    {
        await using var rig = await Rig.StartAsync(writeToml: false);
        rig.Script(get: _ => Ok(Dep()));

        var exit = await rig.StatusAsync("dep-9");

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.Contains("ID:            dep-9", rig.Out.ToString());
        Assert.Equal(0, rig.Lists);
        Assert.Single(rig.Polls);
    }

    [Fact]
    public async Task Status_without_an_id_and_without_awid_toml_explains_what_to_do()
    {
        await using var rig = await Rig.StartAsync(writeToml: false);

        var exit = await rig.StatusAsync();

        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("awid deploy status [<deployment-id>]", rig.Err.ToString());
        Assert.Contains("awid.toml", rig.Err.ToString());
        Assert.Empty(rig.Gateway.To("GET", "/api/deploy/deployments"));
    }

    [Fact]
    public async Task Status_without_an_id_for_a_name_nobody_has_says_so_and_points_at_push()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep(id: "dep-other", name: "other")}]"));

        var exit = await rig.StatusAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("No deployment named 'app'", rig.Err.ToString());
        Assert.Contains("awid deploy push", rig.Err.ToString());
    }

    [Fact]
    public async Task Status_without_an_id_for_an_ambiguous_name_lists_the_ids_and_picks_none()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep(id: "dep-a")},{Dep(id: "dep-b")}]"));

        var exit = await rig.StatusAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("dep-a, dep-b", rig.Err.ToString());
        Assert.Empty(rig.Polls);
        Assert.Empty(rig.Out.ToString());
    }

    [Theory]
    [InlineData("updating", "An update is in progress. Do not push again until this is no longer 'updating'.")]
    [InlineData("running", "Running normally.")]
    [InlineData("starting", "has not passed its health check yet")]
    [InlineData("failed", "If an update failed, the previous version is restored or being restored.")]
    [InlineData("crashlooping", "no longer restarted automatically")]
    [InlineData("deleting", "Being deleted.")]
    public async Task Each_state_is_explained(string status, string meaning)
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep(status: status)}]"), get: _ => Ok(Dep(status: status, lastError: status == "failed" ? "pull failed" : null)));

        Assert.Equal(ExitCodes.Success, await rig.StatusAsync());

        var text = rig.Out.ToString();
        Assert.Contains($"Status:        {status}", text);
        Assert.Contains(meaning, text);
        if (status == "failed") Assert.Contains("Last error:    pull failed", text);
    }

    [Fact]
    public async Task Status_reports_a_rejected_token_a_missing_deployment_and_an_unreachable_platform_without_a_crash()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => new GatewayReply(401));
        Assert.Equal(ExitCodes.Error, await rig.StatusAsync());
        Assert.Contains("awid login", rig.Err.ToString());

        await using var missing = await Rig.StartAsync(writeToml: false);
        missing.Script(get: _ => new GatewayReply(404));
        Assert.Equal(ExitCodes.Error, await missing.StatusAsync("dep-9"));
        Assert.Contains("Deployment 'dep-9' not found.", missing.Err.ToString());

        await using var down = await Rig.StartAsync();
        down.Script(list: _ => new GatewayReply(200, Abort: true));
        Assert.Equal(ExitCodes.Error, await down.StatusAsync());
        Assert.Contains("Could not reach the platform", down.Err.ToString());
    }

    // ---- transport failures and cancellation in every subcommand -----------------------------------------------------------------------------------------

    private static readonly string ImageRef = $"{FakeGateway.Registry}/u/app@sha256:{new string('a', 64)}";

    /// <summary>Every subcommand that talks to the platform, as the arguments a user would type.</summary>
    public static TheoryData<string> Commands => new() { "list", "status", "logs", "delete", "create" };

    private static string[] ArgsFor(string command) => command switch
    {
        "list" => ["list"],
        "status" => ["status", "dep-9"],
        "logs" => ["logs", "dep-9"],
        "delete" => ["delete", "dep-9"],
        "create" => ["create", "--name", "my-app", "--image", ImageRef],
        _ => throw new ArgumentOutOfRangeException(nameof(command)),
    };

    private static int ClosedPort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;                                                                               // nothing listens there any more: connections are refused
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task A_refused_connection_is_a_controlled_error_never_an_unhandled_exception(string command)
    {
        await using var rig = await Rig.StartAsync();

        // A refused loopback connection is normally immediate but can take tens of seconds on a loaded Windows runner (the OS retries); the test is about the error shown once it is refused,
        // so the request timeout is far above that (a CLI timeout would show "did not answer in time" instead).
        var exit = await rig.RunAsync(ArgsFor(command), Fast() with { RequestTimeout = TimeSpan.FromSeconds(120) }, gatewayUrl: $"http://127.0.0.1:{ClosedPort()}");

        Assert.Equal(ExitCodes.Error, exit);
        var err = rig.Err.ToString();
        Assert.Contains("Could not reach the platform", err);
        Assert.DoesNotContain("Exception", err);                                                   // no type names or stack traces
        Assert.DoesNotContain("   at ", err);
        Assert.Empty(rig.Gateway.Requests);                                                        // the working gateway was never involved
        if (command == "create") Assert.Contains("may or may not have been created", err);
        if (command == "delete") Assert.Contains("may or may not have been deleted", err);
        if (command is "list" or "status") Assert.Contains("Nothing was changed.", err);
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task A_timeout_is_a_controlled_error_that_says_the_platform_did_not_answer_and_repeats_nothing(string command)
    {
        await using var rig = await Rig.StartAsync();
        rig.Gateway.Deploy = _ => new GatewayReply(200, "[]", Delay: TimeSpan.FromSeconds(10));      // far longer than the (shortened) request timeout

        // The timeout must cover connecting and sending, or the request can time out before the fake gateway has recorded it, and "asked once" below
        // then sees nothing (it did on a loaded Windows runner with 300 ms). 2 s is still far below the 10 s the gateway holds the answer.
        var exit = await rig.RunAsync(ArgsFor(command), Fast() with { RequestTimeout = TimeSpan.FromSeconds(2) });

        Assert.Equal(ExitCodes.Error, exit);
        var err = rig.Err.ToString();
        Assert.Contains("The platform did not answer in time.", err);
        Assert.DoesNotContain("   at ", err);
        Assert.Single(rig.Gateway.To(command switch { "create" => "POST", "delete" => "DELETE", _ => "GET" }, "/api/deploy/"));   // asked once, never again
        if (command == "create") Assert.Contains("may or may not have been created. It was not created again.", err);
        if (command == "delete") Assert.Contains("may or may not have been deleted", err);
    }

    // ---- Ctrl+C in list, status, create and delete (the behaviour 'awid deploy push' has since 0.2.2) ----------------------------------------------

    private static readonly string[] Mutations = ["POST", "PUT", "DELETE", "PATCH"];

    private static void AssertNoStackTraceAndNotATransportProblem(string err)
    {
        Assert.DoesNotContain("   at ", err);
        Assert.DoesNotContain("Exception", err);
        Assert.DoesNotContain("did not answer", err);                                               // a Ctrl+C is never reported as a timeout ...
        Assert.DoesNotContain("Could not reach", err);                                              // ... or as a connection problem
    }

    [Theory]
    [InlineData("list")]
    [InlineData("status")]
    public async Task Ctrl_C_while_a_read_is_in_flight_is_a_clean_cancellation_that_changed_nothing(string command)
    {
        await using var rig = await Rig.StartAsync();
        rig.Gateway.Deploy = _ => new GatewayReply(200, "[]", Delay: TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();

        var run = rig.RunAsync(ArgsFor(command), ct: cts.Token);
        await UntilAsync(() => rig.Gateway.Requests.Any(r => r.Path.StartsWith("/api/deploy/", StringComparison.Ordinal)));
        cts.Cancel();

        Assert.Equal(ExitCodes.Error, await run);
        Assert.Contains("Cancelled. Nothing was changed.", rig.Err.ToString());
        AssertNoStackTraceAndNotATransportProblem(rig.Err.ToString());
        Assert.Single(rig.Gateway.Requests);                                                           // asked once, never again
        Assert.DoesNotContain(rig.Gateway.Requests, r => Mutations.Contains(r.Method));
    }

    [Fact]
    public async Task Ctrl_C_while_status_looks_up_the_awid_toml_name_stops_before_the_second_read()
    {
        await using var rig = await Rig.StartAsync();
        rig.Gateway.Deploy = _ => new GatewayReply(200, "[]", Delay: TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();

        var run = rig.RunAsync(["status"], ct: cts.Token);
        await UntilAsync(() => rig.Gateway.To("GET", List).Any());
        cts.Cancel();

        Assert.Equal(ExitCodes.Error, await run);
        Assert.Contains("Cancelled. Nothing was changed.", rig.Err.ToString());
        AssertNoStackTraceAndNotATransportProblem(rig.Err.ToString());
        Assert.Equal([$"GET {List}"], rig.Gateway.Requests.Select(r => $"{r.Method} {r.Path}"));
    }

    [Fact]
    public async Task Ctrl_C_while_the_create_request_is_in_flight_says_it_may_have_been_created_and_never_sends_it_again()
    {
        await using var rig = await Rig.StartAsync();
        rig.Gateway.Deploy = _ => new GatewayReply(201, "{}", Delay: TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();

        var run = rig.RunAsync(ArgsFor("create"), ct: cts.Token);
        await UntilAsync(() => rig.Posts.Any());
        cts.Cancel();

        Assert.Equal(ExitCodes.Error, await run);
        var err = rig.Err.ToString();
        Assert.Contains("Interrupted. The request to create 'my-app' may already have been sent and may have succeeded; it will not be sent again.", err);
        Assert.Contains("awid deploy list", err);
        Assert.DoesNotContain("Nothing was changed", err);                                          // never claims that nothing happened
        Assert.DoesNotContain("No deployment was created", err);
        AssertNoStackTraceAndNotATransportProblem(err);
        Assert.Single(rig.Gateway.Requests.Where(r => r.Method != "GET"));                                                         // the one POST, never repeated, nothing deleted
        Assert.Single(rig.Posts);
    }

    [Fact]
    public async Task Ctrl_C_while_the_delete_request_is_in_flight_says_it_may_have_been_sent_and_never_sends_it_again()
    {
        await using var rig = await Rig.StartAsync();
        rig.Gateway.Deploy = _ => new GatewayReply(204, "", Delay: TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();

        var run = rig.RunAsync(ArgsFor("delete"), ct: cts.Token);
        await UntilAsync(() => rig.Gateway.To("DELETE", "/api/deploy/").Any());
        cts.Cancel();

        Assert.Equal(ExitCodes.Error, await run);
        var err = rig.Err.ToString();
        Assert.Contains("Interrupted. The delete of 'dep-9' may already have been sent; it will not be sent again.", err);
        Assert.Contains("awid deploy status dep-9", err);
        Assert.DoesNotContain("Deployment deleted.", rig.Out.ToString());                           // never claims it is gone ...
        Assert.DoesNotContain("Nothing was", err);                                                  // ... nor that nothing happened
        AssertNoStackTraceAndNotATransportProblem(err);
        Assert.Equal(["DELETE /api/deploy/deployments/dep-9"], rig.Gateway.Requests.Select(r => $"{r.Method} {r.Path}"));
    }

    [Theory]
    [InlineData("create", "Cancelled before anything was sent. No deployment was created.")]
    [InlineData("delete", "Cancelled before anything was sent. Nothing was deleted.")]
    public async Task Ctrl_C_before_a_change_is_sent_sends_nothing_and_says_so(string command, string message)
    {
        await using var rig = await Rig.StartAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var exit = await rig.RunAsync(ArgsFor(command), ct: cts.Token);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains(message, rig.Err.ToString());
        AssertNoStackTraceAndNotATransportProblem(rig.Err.ToString());
        Assert.Empty(rig.Gateway.Requests);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("status")]
    public async Task Ctrl_C_before_a_read_is_sent_is_the_same_clean_cancellation(string command)
    {
        await using var rig = await Rig.StartAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var exit = await rig.RunAsync(ArgsFor(command), ct: cts.Token);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("Cancelled. Nothing was changed.", rig.Err.ToString());
        AssertNoStackTraceAndNotATransportProblem(rig.Err.ToString());
        Assert.DoesNotContain(rig.Gateway.Requests, r => Mutations.Contains(r.Method));
    }

    [Fact]
    public async Task Ctrl_C_while_the_logs_load_still_ends_them_quietly_as_before()
    {
        await using var rig = await Rig.StartAsync();
        rig.Gateway.Deploy = _ => new GatewayReply(200, "line\n", Delay: TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();

        var run = rig.RunAsync(ArgsFor("logs"), ct: cts.Token);
        await UntilAsync(() => rig.Gateway.Requests.Any(r => r.Path.Contains("/logs", StringComparison.Ordinal)));
        cts.Cancel();

        Assert.Equal(ExitCodes.Success, await run);
        Assert.Equal("", rig.Err.ToString());
    }

    [Fact]
    public async Task A_log_stream_cut_in_the_middle_keeps_what_arrived_and_says_it_was_interrupted()
    {
        await using var rig = await Rig.StartAsync();
        rig.Gateway.Deploy = _ => new GatewayReply(200, "first line\nsecond li", Abort: true);

        var exit = await rig.RunAsync(ArgsFor("logs"));

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("first line", rig.Out.ToString());                                          // what arrived is not thrown away
        Assert.Contains("The log output was interrupted. Run the command again to see the latest lines.", rig.Err.ToString());
        Assert.DoesNotContain("   at ", rig.Err.ToString());
    }

    [Theory]
    [InlineData("dropped")]
    [InlineData("timeout")]
    public async Task A_push_whose_create_step_gets_no_answer_says_the_outcome_is_uncertain_does_not_create_again_and_the_next_push_updates_what_exists(string how)
    {
        await using var rig = await Rig.StartAsync();
        var created = false;
        rig.Script(
            list: _ => Ok(created ? $"[{Dep(status: "starting")}]" : "[]"),
            post: _ => { created = true; return how == "dropped" ? new GatewayReply(201, Abort: true) : new GatewayReply(201, Dep(status: "starting"), Delay: TimeSpan.FromSeconds(5)); },
            put: _ => Ok(Dep(status: "starting", updatedAt: After)));

        var first = await rig.PushAsync(Fast() with { RequestTimeout = TimeSpan.FromMilliseconds(400) });

        Assert.Equal(ExitCodes.Error, first);
        var err = rig.Err.ToString();
        Assert.Contains("No confirmation from the platform for the new deployment", err);
        Assert.Contains("may or may not have been created, and it was not created again", err);
        Assert.Contains(rig.Digest.Split('@')[^1], err);                                                        // the pushed image is not lost
        Assert.Contains("it updates one that exists instead of creating a second", err);
        Assert.DoesNotContain("   at ", err);
        Assert.Single(rig.Posts);                                                                   // never sent twice

        var second = await rig.PushAsync();                                                         // what the message says to do

        Assert.Equal(ExitCodes.Success, second);
        Assert.Single(rig.Posts);                                                                   // still one create
        Assert.Single(rig.Puts);                                                                    // the second push updated what the first one made
    }

    [Fact]
    public async Task An_update_that_gets_no_answer_is_still_never_sent_again_even_when_the_status_cannot_be_read_either()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(
            list: _ => Ok($"[{Dep(updatedAt: Before)}]"),
            put: _ => new GatewayReply(200, Abort: true),
            get: _ => new GatewayReply(200, Abort: true));

        var exit = await rig.PushAsync(Fast(pollFor: TimeSpan.FromMilliseconds(300)));

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Single(rig.Puts);
        Assert.Contains("Do NOT push again", rig.Err.ToString());
        Assert.DoesNotContain("   at ", rig.Err.ToString());
    }

    // ---- environment variables: sent only when awid.toml says what they are -----------------------------------------------------------------

    private static bool HasEnvVars(GatewayRequest request) => BodyOf(request).TryGetProperty("envVars", out var env) && env.ValueKind != JsonValueKind.Null;

    [Fact]
    public async Task A_push_whose_awid_toml_has_no_env_section_sends_no_environment_so_an_update_cannot_remove_the_deployments_variables()
    {
        await using var rig = await Rig.StartAsync();
        rig.Script(list: _ => Ok($"[{Dep(updatedAt: Before)}]"), put: _ => Ok(Dep(status: "starting", updatedAt: After)));

        var exit = await rig.PushAsync();

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        var put = Assert.Single(rig.Puts);
        Assert.False(HasEnvVars(put), put.Body);                                                  // the property is not in the request at all
    }

    [Fact]
    public async Task A_push_whose_awid_toml_has_an_empty_env_section_sends_an_empty_environment_which_clears_the_variables()
    {
        await using var rig = await Rig.StartAsync(extraToml: "[env]\n");
        rig.Script(list: _ => Ok($"[{Dep(updatedAt: Before)}]"), put: _ => Ok(Dep(status: "starting", updatedAt: After)));

        var exit = await rig.PushAsync();

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        var env = BodyOf(Assert.Single(rig.Puts)).GetProperty("envVars");
        Assert.Equal(JsonValueKind.Object, env.ValueKind);
        Assert.Empty(env.EnumerateObject());
    }

    [Fact]
    public async Task A_push_with_an_env_section_sends_exactly_the_listed_variables_as_the_complete_set()
    {
        await using var rig = await Rig.StartAsync(extraToml: "[env]\nMODE = \"new\"\nOTHER = \"2\"\n");
        rig.Script(list: _ => Ok($"[{Dep(updatedAt: Before)}]"), put: _ => Ok(Dep(status: "starting", updatedAt: After)));

        Assert.Equal(ExitCodes.Success, await rig.PushAsync());

        var env = BodyOf(Assert.Single(rig.Puts)).GetProperty("envVars");
        Assert.Equal(new[] { "MODE", "OTHER" }, env.EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public async Task The_first_push_without_an_env_section_creates_a_deployment_without_sending_an_environment()
    {
        await using var rig = await Rig.StartAsync();

        Assert.Equal(ExitCodes.Success, await rig.PushAsync());

        Assert.False(HasEnvVars(Assert.Single(rig.Posts)));                                       // the platform reads "none" as "no variables"
    }

    [Fact]
    public void An_env_section_is_recognised_even_when_it_is_empty_and_its_absence_is_too()
    {
        static AwidToml Load(string text)
        {
            var dir = Path.Combine(Path.GetTempPath(), "awid-toml-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, "awid.toml"), text);
                return AwidToml.TryLoad(dir)!;
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        var withEmpty = Load("name = \"a\"\nimage = \"r/a\"\n[env]\n");
        var withEntries = Load("name = \"a\"\nimage = \"r/a\"\n[env]\nX = \"1\"\n");
        var without = Load("name = \"a\"\nimage = \"r/a\"\n");

        Assert.True(withEmpty.HasEnvSection);
        Assert.Empty(withEmpty.Env);
        Assert.True(withEntries.HasEnvSection);
        Assert.Equal("1", withEntries.Env["X"]);
        Assert.False(without.HasEnvSection);
    }

    // ---- restart --------------------------------------------------------------------------------------------------------------------------

    private const string RestartItem = "/api/deploy/deployments/dep-9/restart";

    private static void ScriptRestart(Rig rig, Func<int, GatewayReply> restart, Func<int, GatewayReply>? list = null)
    {
        var n = 0;
        rig.Script(list: list);
        var scripted = rig.Gateway.Deploy!;
        rig.Gateway.Deploy = r => r is { Method: "POST", Path: RestartItem } ? restart(Interlocked.Increment(ref n)) : scripted(r);
    }

    [Fact]
    public async Task Restart_by_id_posts_once_with_the_token_and_the_csrf_header_and_reports_the_deployment()
    {
        await using var rig = await Rig.StartAsync(writeToml: false);
        ScriptRestart(rig, _ => Ok(Dep(status: "starting", updatedAt: After)));

        var exit = await rig.RunAsync(["restart", "dep-9"]);

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        var post = Assert.Single(rig.Gateway.To("POST", RestartItem));
        Assert.Equal("Bearer test-token", post.Authorization);
        Assert.True(post.HasCsrf);
        Assert.Equal("", post.Body);
        Assert.Contains("Deployment restarted!", rig.Out.ToString());
        Assert.Contains("ID:     dep-9", rig.Out.ToString());
        Assert.DoesNotContain(rig.Gateway.Requests, r => r.Method == "POST" && r.Path == List);   // never a creation
        Assert.Empty(rig.Builds);                                                                 // never a build
    }

    [Fact]
    public async Task Restart_without_an_id_restarts_the_deployment_named_in_awid_toml()
    {
        await using var rig = await Rig.StartAsync();
        ScriptRestart(rig, _ => Ok(Dep(status: "starting", updatedAt: After)), list: _ => Ok($"[{Dep(updatedAt: Before)}]"));

        var exit = await rig.RunAsync(["restart"]);

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.Single(rig.Gateway.To("POST", RestartItem));
    }

    [Fact]
    public async Task Restart_without_an_id_and_with_several_deployments_of_that_name_or_none_restarts_nothing()
    {
        await using var several = await Rig.StartAsync();
        ScriptRestart(several, _ => Ok(Dep()), list: _ => Ok($"[{Dep(id: "dep-a")},{Dep(id: "dep-b")}]"));
        Assert.Equal(ExitCodes.Error, await several.RunAsync(["restart"]));
        Assert.Contains("dep-a, dep-b", several.Err.ToString());
        Assert.Empty(several.Gateway.To("POST", "/api/deploy/deployments/dep-"));

        await using var none = await Rig.StartAsync();
        ScriptRestart(none, _ => Ok(Dep()), list: _ => Ok("[]"));
        Assert.Equal(ExitCodes.Error, await none.RunAsync(["restart"]));
        Assert.Contains("No deployment named 'app'", none.Err.ToString());
        Assert.Empty(none.Gateway.To("POST", "/api/deploy/deployments/dep-"));
    }

    [Fact]
    public async Task Restart_without_an_id_and_without_an_awid_toml_sends_nothing_and_explains()
    {
        await using var rig = await Rig.StartAsync(writeToml: false);
        ScriptRestart(rig, _ => Ok(Dep()));

        var exit = await rig.RunAsync(["restart"]);

        Assert.NotEqual(ExitCodes.Success, exit);
        Assert.Contains("awid deploy restart", rig.Err.ToString() + rig.Out.ToString());
        Assert.Empty(rig.Gateway.To("POST", "/api/deploy/deployments/"));
    }

    [Fact]
    public async Task A_refused_restart_is_reported_once_with_the_reason_and_not_repeated()
    {
        await using var rig = await Rig.StartAsync(writeToml: false);
        ScriptRestart(rig, _ => Problem(409, "Update in progress", "Another update or restart of this deployment is still in progress."));

        var exit = await rig.RunAsync(["restart", "dep-9"]);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("Another update or restart of this deployment is still in progress.", rig.Err.ToString());
        Assert.Single(rig.Gateway.To("POST", RestartItem));
        Assert.DoesNotContain("Deployment restarted", rig.Out.ToString());
    }

    [Theory]
    [InlineData("gateway-504")]
    [InlineData("dropped-connection")]
    [InlineData("did-not-finish")]
    public async Task A_restart_whose_answer_was_lost_is_never_sent_again_and_says_it_may_be_running(string kind)
    {
        await using var rig = await Rig.StartAsync(writeToml: false);
        ScriptRestart(rig, _ => kind switch
        {
            "gateway-504" => Problem(504, "The restart is taking longer than expected", "The restart was sent and is still being applied.", outcome: "unknown"),
            "dropped-connection" => new GatewayReply(200, Abort: true),
            _ => Problem(500, "Update did not finish", "The restart did not finish. The previous version is being restored automatically; check the deployment's status."),
        });

        var exit = await rig.RunAsync(["restart", "dep-9"]);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Single(rig.Gateway.To("POST", RestartItem));                                       // once, ever
        Assert.Contains("will NOT be sent again", rig.Err.ToString());
        Assert.DoesNotContain("Deployment restarted", rig.Out.ToString());
        Assert.DoesNotContain("   at ", rig.Err.ToString());
    }

    [Fact]
    public async Task A_restart_answered_for_another_deployment_is_not_reported_as_a_success()
    {
        await using var rig = await Rig.StartAsync(writeToml: false);
        ScriptRestart(rig, _ => Ok(Dep(id: "dep-other")));

        var exit = await rig.RunAsync(["restart", "dep-9"]);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("a different deployment", rig.Err.ToString());
        Assert.DoesNotContain("Deployment restarted", rig.Out.ToString());
    }

    [Fact]
    public void The_help_describes_restart_and_the_environment_rule_of_a_push()
    {
        var help = System.Text.RegularExpressions.Regex.Replace(DeployCommand.HelpText, @"\s+", " ");

        Assert.Contains("awid deploy restart [<id>] Restart a deployment", help);
        Assert.Contains("Its environment variables are kept.", help);
        Assert.Contains("an awid.toml WITHOUT an [env] section leaves the deployment's variables exactly as they are", help);
    }

    // ---- help ----------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_help_describes_the_actual_workflow()
    {
        var help = System.Text.RegularExpressions.Regex.Replace(DeployCommand.HelpText, @"\s+", " ");   // the wrapping is not the contract

        Assert.Contains("awid deploy status [<id>] Show the status of a deployment. Without an id: the deployment named in awid.toml", help);
        Assert.Contains("creates the deployment the first time, updates the SAME deployment (id and URL) afterwards", help);
        Assert.Contains("A deployment's name cannot be changed", help);
        Assert.Contains("several have that name: nothing is pushed", help);
        Assert.Contains("It never sends the same update twice", help);
        Assert.Contains("do not push again until 'awid deploy status' no longer shows 'updating'", help);
    }
}
