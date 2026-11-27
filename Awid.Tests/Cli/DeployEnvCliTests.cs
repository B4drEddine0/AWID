using System.Text.Json;
using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Cli.Deploy;

namespace Awid.Tests.Cli;

/// <summary>
/// <c>awid deploy env list | set | remove</c> and the [env] safeguard of <c>awid deploy push</c>, against a scripted Gateway. A secret's value never appears in any output and never on a command line; one command
/// is ONE request (one restart on the platform); the consequence is said before anything is sent; and nothing is sent twice when the outcome is unknown.
/// </summary>
public sealed class DeployEnvCliTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private const string Item = "/api/deploy/deployments/" + Id;
    private const string EnvPath = Item + "/env";
    private const string Secret = "TOP-SECRET-VALUE-never-print-4711";

    private static string Dep(string name = "app", string[]? names = null) =>
        JsonSerializer.Serialize(new { deploymentId = Id, name, publicUrl = "https://app.example.test", status = "running", createdAt = DateTimeOffset.UtcNow, envVarNames = names });

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _work = Path.Combine(Path.GetTempPath(), "awid-env-cli", Guid.NewGuid().ToString("N"));
        private readonly string _config;
        public Timeline Timeline { get; } = new();
        public FakeGateway Gateway { get; private set; } = null!;
        public StringWriter Out { get; } = new();
        public StringWriter Err { get; } = new();
        public string Everything => Out.ToString() + Err.ToString();
        public Dictionary<string, string> ShellEnvironment { get; } = [];
        public string Work => _work;

        /// <summary>The variables the fake platform holds: (secret, value).</summary>
        public List<(string Name, bool Secret, string? Value)> Variables { get; } = [("DATABASE_URL", true, null), ("LOG_LEVEL", false, "info")];

        public Func<GatewayRequest, GatewayReply?>? Post { get; set; }

        private Rig() { _config = Path.Combine(_work, "cfg"); Directory.CreateDirectory(_config); }

        public static async Task<Rig> StartAsync(bool toml = true)
        {
            var rig = new Rig();
            rig.Gateway = await FakeGateway.StartAsync(rig.Timeline);
            if (toml) File.WriteAllText(Path.Combine(rig._work, "awid.toml"), "name = \"app\"\nimage = \"registry.example.test/u/app\"\n");
            rig.Gateway.Deploy = r =>
            {
                if (r.Method == "GET" && r.Path == "/api/deploy/deployments") return new GatewayReply(200, "[" + Dep(names: [.. rig.Variables.Select(v => v.Name)]) + "]");
                if (r.Method == "GET" && r.Path == Item) return new GatewayReply(200, Dep());
                if (r.Method == "GET" && r.Path == EnvPath)
                    return new GatewayReply(200, JsonSerializer.Serialize(new { variables = rig.Variables.Select(v => new { name = v.Name, secret = v.Secret, value = v.Secret ? null : v.Value }), max = 128, deploymentName = "app" }));
                if (r.Method == "POST" && r.Path == EnvPath) return rig.Post?.Invoke(r) ?? new GatewayReply(200, JsonSerializer.Serialize(new { changed = true, added = new[] { "X" }, updated = Array.Empty<string>(), removed = Array.Empty<string>(), notFound = Array.Empty<string>(), nowPlain = Array.Empty<string>(), nowSecret = Array.Empty<string>(), status = "starting" }));
                return null;
            };
            return rig;
        }

        public IEnumerable<GatewayRequest> Posts => Gateway.To("POST", EnvPath);

        public Task<int> RunAsync(string[] args, string? input = null, bool interactive = false)
        {
            var env = new Dictionary<string, string> { ["AWID_TOKEN"] = "test-token" };
            var settings = new CliSettings(_config, name => env.GetValueOrDefault(name));
            var reader = input is null ? null : new StringReader(input);
            var command = new DeployCommand(Out, Err, settings, _work, new FakeDocker(Timeline), name => ShellEnvironment.GetValueOrDefault(name), Path.Combine(_work, "tmp"),
                new PushTiming(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(150)), reader, interactive || input is not null);
            return command.RunAsync(CommandLine.Parse([.. args, "--gateway", Gateway.BaseUri.ToString()]), CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            await Gateway.DisposeAsync();
            try { Directory.Delete(_work, true); } catch (IOException) { }
        }
    }

    private static JsonElement Body(GatewayRequest request) => JsonDocument.Parse(request.Body).RootElement;

    // ---- list ---------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task List_shows_names_kinds_and_plain_values_and_says_that_secret_values_are_never_shown()
    {
        await using var rig = await Rig.StartAsync();

        var exit = await rig.RunAsync(["env", "list"]);

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        var text = rig.Out.ToString();
        Assert.Contains("Secret values are never shown", text);
        Assert.Contains("DATABASE_URL", text);
        Assert.Contains("(hidden)", text);
        Assert.Contains("LOG_LEVEL", text);
        Assert.Contains("info", text);
        Assert.Empty(rig.Posts);
    }

    [Fact]
    public async Task List_by_id_needs_no_awid_toml_and_an_unknown_id_is_said()
    {
        await using var rig = await Rig.StartAsync(toml: false);

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(["env", "list", Id]));
        var missing = await rig.RunAsync(["env", "list", new string('f', 32)]);

        Assert.Equal(ExitCodes.Error, missing);
        Assert.Contains("No deployment", rig.Err.ToString());
    }

    [Fact]
    public async Task Without_an_id_and_without_awid_toml_the_command_says_what_to_do()
    {
        await using var rig = await Rig.StartAsync(toml: false);

        var exit = await rig.RunAsync(["env", "list"]);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("awid.toml", rig.Err.ToString());
    }

    // ---- set: where values may come from ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_value_typed_at_the_prompt_is_sent_in_one_request_and_never_printed()
    {
        await using var rig = await Rig.StartAsync();

        var exit = await rig.RunAsync(["env", "set", "STRIPE_KEY", "--yes"], input: Secret + "\n");

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        var post = Assert.Single(rig.Posts);
        var item = Body(post).GetProperty("set")[0];
        Assert.Equal(("STRIPE_KEY", Secret, true), (item.GetProperty("name").GetString(), item.GetProperty("value").GetString(), item.GetProperty("secret").GetBoolean()));
        Assert.DoesNotContain(Secret, rig.Everything);
        Assert.Contains("hidden", rig.Err.ToString());
        Assert.True(post.HasCsrf);
    }

    [Fact]
    public async Task Several_variables_are_ONE_request_and_the_restart_is_explained_before_it_is_sent()
    {
        await using var rig = await Rig.StartAsync();
        rig.ShellEnvironment["A_KEY"] = "1"; rig.ShellEnvironment["B_TOKEN"] = "2"; rig.ShellEnvironment["C_URL"] = "3";

        var exit = await rig.RunAsync(["env", "set", "A_KEY", "B_TOKEN", "C_URL", "--from-env", "--yes"]);

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.Single(rig.Posts);
        Assert.Equal(["A_KEY", "B_TOKEN", "C_URL"], Body(rig.Posts.Single()).GetProperty("set").EnumerateArray().Select(e => e.GetProperty("name").GetString()));
        var text = rig.Out.ToString();
        Assert.Contains("restarts 'app' ONCE", text);
        Assert.Contains("45 seconds", text);
        Assert.Contains("restored automatically", text);
        Assert.True(text.IndexOf("restarts 'app' ONCE", StringComparison.Ordinal) < text.IndexOf("Applying", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_value_from_standard_input_loses_one_trailing_newline_and_nothing_else()
    {
        await using var rig = await Rig.StartAsync();

        var exit = await rig.RunAsync(["env", "set", "PRIVATE_KEY", "--stdin", "--yes"], input: "line1\nline2\n\n");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("line1\nline2\n", Body(rig.Posts.Single()).GetProperty("set")[0].GetProperty("value").GetString());
    }

    [Fact]
    public async Task Stdin_means_exactly_one_variable()
    {
        await using var rig = await Rig.StartAsync();

        var exit = await rig.RunAsync(["env", "set", "A_KEY", "B_KEY", "--stdin", "--yes"], input: "x\n");

        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Empty(rig.Posts);
    }

    [Fact]
    public async Task From_env_takes_the_value_from_this_shell_and_a_missing_one_changes_nothing()
    {
        await using var rig = await Rig.StartAsync();
        rig.ShellEnvironment["HAVE_TOKEN"] = Secret;

        var missing = await rig.RunAsync(["env", "set", "HAVE_TOKEN", "NOT_SET_TOKEN", "--from-env", "--yes"]);

        Assert.Equal(ExitCodes.Error, missing);
        Assert.Contains("NOT_SET_TOKEN", rig.Err.ToString());
        Assert.Empty(rig.Posts);
        Assert.DoesNotContain(Secret, rig.Everything);
    }

    [Fact]
    public async Task A_file_sets_every_variable_in_it_in_one_request_and_a_broken_line_is_reported_by_number_without_its_text()
    {
        await using var rig = await Rig.StartAsync();
        File.WriteAllText(Path.Combine(rig.Work, ".env.production"), $"# comment\nDATABASE_URL=\"postgres://u:{Secret}@h/db\"\nexport LOG_LEVEL=debug # trailing\nEMPTY=\n");

        var ok = await rig.RunAsync(["env", "set", "--from-file", ".env.production", "--yes"]);

        Assert.True(ok == ExitCodes.Success, rig.Everything);
        var items = Body(rig.Posts.Single()).GetProperty("set").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!, e => e.GetProperty("value").GetString());
        Assert.Equal(new Dictionary<string, string?> { ["DATABASE_URL"] = $"postgres://u:{Secret}@h/db", ["LOG_LEVEL"] = "debug", ["EMPTY"] = "" }, items);
        Assert.DoesNotContain(Secret, rig.Everything);

        File.WriteAllText(Path.Combine(rig.Work, "bad.env"), $"GOOD=1\nthis line has {Secret} and no equals sign\n1BAD={Secret}\nGOOD=2\n");
        var bad = await rig.RunAsync(["env", "set", "--from-file", "bad.env", "--yes"]);

        Assert.Equal(ExitCodes.Error, bad);
        Assert.Single(rig.Posts);                                  // still only the first request
        Assert.Contains("line 2", rig.Err.ToString());
        Assert.Contains("line 3", rig.Err.ToString());
        Assert.Contains("line 4", rig.Err.ToString());
        Assert.DoesNotContain(Secret, rig.Everything);
    }

    // ---- set: values on the command line --------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("STRIPE_SECRET_KEY")]
    [InlineData("MY_API_KEY")]
    [InlineData("SOMETHING_UNUSUAL")]      // uncertain defaults to secret
    public async Task A_value_for_a_secret_is_refused_on_the_command_line_and_never_echoed(string name)
    {
        await using var rig = await Rig.StartAsync();

        var exit = await rig.RunAsync(["env", "set", $"{name}={Secret}", "--yes"]);

        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Empty(rig.Posts);
        var text = rig.Err.ToString();
        Assert.DoesNotContain(Secret, rig.Everything);
        Assert.Contains("shell history", text);
        Assert.Contains("--stdin", text);
        Assert.Contains("--from-env", text);
    }

    [Theory]
    [InlineData("NODE_ENV=production", "NODE_ENV", false)]
    [InlineData("LOG_LEVEL=debug", "LOG_LEVEL", false)]
    [InlineData("NEXT_PUBLIC_SITE=https://x.example", "NEXT_PUBLIC_SITE", false)]
    public async Task A_value_for_a_plain_variable_may_be_on_the_command_line(string argument, string name, bool secret)
    {
        await using var rig = await Rig.StartAsync();
        rig.Variables.Clear();   // new variables: the heuristic decides

        var exit = await rig.RunAsync(["env", "set", argument, "--yes"]);

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        var item = Body(rig.Posts.Single()).GetProperty("set")[0];
        Assert.Equal((name, secret), (item.GetProperty("name").GetString(), item.GetProperty("secret").GetBoolean()));
    }

    [Fact]
    public async Task The_plain_flag_allows_a_command_line_value_for_an_unknown_name_and_the_secret_flag_never_does()
    {
        await using var rig = await Rig.StartAsync();

        var plain = await rig.RunAsync(["env", "set", "BRAND_COLOR=blue", "--plain", "--yes"]);
        var secret = await rig.RunAsync(["env", "set", $"BRAND_COLOR2={Secret}", "--secret", "--yes"]);
        var both = await rig.RunAsync(["env", "set", "X_Y", "--plain", "--secret", "--yes"]);

        Assert.Equal(ExitCodes.Success, plain);
        Assert.False(Body(rig.Posts.Single()).GetProperty("set")[0].GetProperty("secret").GetBoolean());
        Assert.Equal(ExitCodes.Usage, secret);
        Assert.Equal(ExitCodes.Usage, both);
        Assert.Single(rig.Posts);
        Assert.DoesNotContain(Secret, rig.Everything);
    }

    [Fact]
    public async Task A_credential_looking_name_is_secret_even_when_the_user_says_nothing_and_the_reason_is_shown()
    {
        await using var rig = await Rig.StartAsync();

        await rig.RunAsync(["env", "set", "SENDGRID_API_KEY", "--stdin", "--yes"], input: Secret);

        Assert.True(Body(rig.Posts.Single()).GetProperty("set")[0].GetProperty("secret").GetBoolean());
        Assert.Contains("secret:", rig.Out.ToString());
    }

    [Fact]
    public async Task An_existing_variable_keeps_its_flag_unless_the_user_says_otherwise()
    {
        await using var rig = await Rig.StartAsync();

        await rig.RunAsync(["env", "set", "LOG_LEVEL", "--stdin", "--yes"], input: "warn");           // exists, plain
        var body = Body(rig.Posts.Single()).GetProperty("set")[0];

        Assert.False(body.TryGetProperty("secret", out _));                                              // omitted: the platform keeps its flag
        Assert.Contains("update", rig.Out.ToString());
    }

    // ---- consent --------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Without_yes_and_without_a_terminal_nothing_is_sent()
    {
        await using var rig = await Rig.StartAsync();
        rig.ShellEnvironment["A_KEY"] = "1";

        var exit = await rig.RunAsync(["env", "set", "A_KEY", "--from-env"], interactive: false);

        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Empty(rig.Posts);
        Assert.Contains("--yes", rig.Err.ToString());
    }

    [Theory]
    [InlineData("y\n", true)]
    [InlineData("yes\n", true)]
    [InlineData("n\n", false)]
    [InlineData("\n", false)]
    [InlineData("maybe\n", false)]
    public async Task At_a_terminal_the_restart_is_confirmed_and_anything_but_yes_changes_nothing(string answer, bool sent)
    {
        await using var rig = await Rig.StartAsync();
        rig.ShellEnvironment["A_KEY"] = "1";

        var exit = await rig.RunAsync(["env", "set", "A_KEY", "--from-env"], input: answer);

        Assert.Equal(sent, rig.Posts.Any());
        Assert.Equal(sent ? ExitCodes.Success : ExitCodes.Error, exit);
        Assert.Contains("Apply and restart now? [y/N]", rig.Out.ToString());
        if (!sent) Assert.Contains("Nothing was changed", rig.Out.ToString());
    }

    // ---- remove -----------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Remove_names_what_it_removes_and_sends_one_request()
    {
        await using var rig = await Rig.StartAsync();

        var exit = await rig.RunAsync(["env", "remove", "DATABASE_URL", "LOG_LEVEL", "--yes"]);

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.Equal(["DATABASE_URL", "LOG_LEVEL"], Body(rig.Posts.Single()).GetProperty("remove").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("remove  DATABASE_URL", rig.Out.ToString());
        Assert.Contains("restarts 'app' ONCE", rig.Out.ToString());
    }

    [Fact]
    public async Task Removing_a_variable_that_is_not_set_restarts_nothing()
    {
        await using var rig = await Rig.StartAsync();

        var exit = await rig.RunAsync(["env", "remove", "NOT_THERE", "--yes"]);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Empty(rig.Posts);
        Assert.Contains("'NOT_THERE' is not set", rig.Err.ToString());
        Assert.Contains("not restarted", rig.Out.ToString());
    }

    [Fact]
    public async Task Remove_needs_a_name_and_a_set_needs_one_too()
    {
        await using var rig = await Rig.StartAsync();

        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(["env", "remove", "--yes"]));
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(["env", "set", "--yes"]));
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(["env"]));
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(["env", "frobnicate"]));
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(["env", "list", "--bogus", "x"]));
        Assert.Empty(rig.Posts);
    }

    // ---- what the platform answers ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_refusal_is_reported_with_the_platforms_reason_and_not_retried()
    {
        await using var rig = await Rig.StartAsync();
        rig.Post = _ => new GatewayReply(409, JsonSerializer.Serialize(new { title = "Environment changed", detail = "The environment changed while you were editing it. Read it again and repeat your change.", status = 409 }));
        rig.ShellEnvironment["A_KEY"] = "1";

        var exit = await rig.RunAsync(["env", "set", "A_KEY", "--from-env", "--yes"]);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("repeat your change", rig.Err.ToString());
        Assert.Single(rig.Posts);
    }

    [Fact]
    public async Task When_the_answer_is_lost_the_change_is_not_sent_again_and_the_user_is_told_to_check_the_status()
    {
        await using var rig = await Rig.StartAsync();
        rig.Post = _ => new GatewayReply(200, Abort: true);
        rig.ShellEnvironment["A_KEY"] = "1";

        var exit = await rig.RunAsync(["env", "set", "A_KEY", "--from-env", "--yes"]);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Single(rig.Posts);
        Assert.Contains("will NOT be sent again", rig.Err.ToString());
        Assert.Contains("awid deploy status", rig.Err.ToString());
    }

    [Fact]
    public async Task A_no_op_answer_says_nothing_was_restarted()
    {
        await using var rig = await Rig.StartAsync();
        rig.Post = _ => new GatewayReply(200, JsonSerializer.Serialize(new { changed = false, added = Array.Empty<string>(), message = "Nothing changed: the environment already is what you asked for, so the deployment was not restarted." }));
        rig.ShellEnvironment["A_KEY"] = "1";

        var exit = await rig.RunAsync(["env", "set", "A_KEY", "--from-env", "--yes"]);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("not restarted", rig.Out.ToString());
    }

    [Fact]
    public async Task A_platform_without_the_environment_api_is_said_plainly()
    {
        await using var rig = await Rig.StartAsync();
        rig.Gateway.Deploy = r => r.Method == "GET" && r.Path == "/api/deploy/deployments" ? new GatewayReply(200, "[" + Dep() + "]") : r.Path == EnvPath ? new GatewayReply(404) : null;

        var exit = await rig.RunAsync(["env", "list"]);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("environment management", rig.Err.ToString());
    }

    // ---- awid deploy push with an [env] section: nothing is removed silently ------------------------------------------------------------------------------------------------

    private static async Task<(Rig Rig, FakeDocker Docker)> PushRigAsync(string toml, string[] existing, Func<GatewayRequest, GatewayReply?>? extra = null)
    {
        var rig = await Rig.StartAsync(toml: false);
        File.WriteAllText(Path.Combine(rig.Work, "awid.toml"), toml);
        File.WriteAllText(Path.Combine(rig.Work, "Dockerfile"), "FROM scratch\n");
        var docker = new FakeDocker(rig.Timeline) { RepoDigestsJson = JsonSerializer.Serialize(new[] { $"{FakeGateway.Registry}/{rig.Gateway.Namespace}/app@sha256:{new string('a', 64)}" }) };
        rig.Gateway.Deploy = r =>
        {
            if (extra?.Invoke(r) is { } scripted) return scripted;
            if (r.Method == "GET" && r.Path == "/api/deploy/deployments") return new GatewayReply(200, "[" + Dep(names: existing) + "]");
            if (r.Method == "PUT" && r.Path == Item) return new GatewayReply(200, Dep());
            return null;
        };
        return (rig, docker);
    }

    private static Task<int> PushAsync(Rig rig, FakeDocker docker, string[] extraArgs, string? input = null, bool interactive = false)
    {
        // The tests write "/ns/app"; the image must be in the fake platform's own namespace.
        var tomlPath = Path.Combine(rig.Work, "awid.toml");
        File.WriteAllText(tomlPath, File.ReadAllText(tomlPath).Replace("/ns/app", "/" + rig.Gateway.Namespace + "/app"));
        var settings = new CliSettings(Path.Combine(rig.Work, "cfg"), name => name == "AWID_TOKEN" ? "test-token" : null);
        var command = new DeployCommand(rig.Out, rig.Err, settings, rig.Work, docker, _ => null, Path.Combine(rig.Work, "tmp"),
            new PushTiming(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(150)), input is null ? null : new StringReader(input), interactive || input is not null);
        return command.RunAsync(CommandLine.Parse(["push", .. extraArgs, "--gateway", rig.Gateway.BaseUri.ToString()]), CancellationToken.None);
    }

    private string TomlWithEnv(string env) => $"name = \"app\"\nimage = \"{FakeGateway.Registry}/ns/app\"\n[env]\n{env}\n";

    [Fact]
    public async Task A_push_whose_env_section_would_remove_variables_names_them_and_in_CI_refuses_before_building()
    {
        var (rig, docker) = await PushRigAsync("", ["DATABASE_URL", "LOG_LEVEL", "KEEP_ME"]);
        await using var scope = rig;
        File.WriteAllText(Path.Combine(rig.Work, "awid.toml"), TomlWithEnv("KEEP_ME = \"1\""));

        var exit = await PushAsync(rig, docker, []);

        Assert.Equal(ExitCodes.Error, exit);
        var text = rig.Err.ToString();
        Assert.Contains("would REMOVE 2 environment variable(s)", text);
        Assert.Contains("    DATABASE_URL", text);
        Assert.Contains("    LOG_LEVEL", text);
        Assert.DoesNotContain("KEEP_ME\n", text.Replace("\r", ""));      // the variable that stays is not listed as removed
        Assert.Contains("--allow-env-removal", text);
        Assert.Empty(docker.Calls.Where(c => c.Verb == "build"));        // nothing was built
        Assert.Empty(rig.Gateway.To("PUT", Item));
    }

    [Fact]
    public async Task The_explicit_flag_allows_the_removal_and_the_push_then_goes_through()
    {
        var (rig, docker) = await PushRigAsync("", ["DATABASE_URL", "KEEP_ME"]);
        await using var scope = rig;
        File.WriteAllText(Path.Combine(rig.Work, "awid.toml"), TomlWithEnv("KEEP_ME = \"1\""));

        var exit = await PushAsync(rig, docker, ["--allow-env-removal"]);

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.Single(rig.Gateway.To("PUT", Item));
        Assert.Contains("DATABASE_URL", rig.Err.ToString());            // still named, even when allowed
    }

    [Fact]
    public async Task Yes_alone_does_not_authorise_a_removal()
    {
        var (rig, docker) = await PushRigAsync("", ["DATABASE_URL"]);
        await using var scope = rig;
        File.WriteAllText(Path.Combine(rig.Work, "awid.toml"), TomlWithEnv("OTHER = \"1\""));

        var exit = await PushAsync(rig, docker, ["--yes"]);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Empty(rig.Gateway.To("PUT", Item));
    }

    [Theory]
    [InlineData("yes\n", true)]
    [InlineData("YES\n", true)]
    [InlineData("y\n", false)]
    [InlineData("\n", false)]
    [InlineData("no\n", false)]
    public async Task At_a_terminal_a_removal_needs_the_word_yes(string answer, bool goes)
    {
        var (rig, docker) = await PushRigAsync("", ["DATABASE_URL"]);
        await using var scope = rig;
        File.WriteAllText(Path.Combine(rig.Work, "awid.toml"), TomlWithEnv("OTHER = \"1\""));

        var exit = await PushAsync(rig, docker, [], input: answer);

        Assert.Equal(goes ? ExitCodes.Success : ExitCodes.Error, exit);
        Assert.Equal(goes, rig.Gateway.To("PUT", Item).Any());
        Assert.Contains("Type 'yes'", rig.Err.ToString());
    }

    [Fact]
    public async Task An_env_section_that_lists_everything_removes_nothing_and_asks_nothing()
    {
        var (rig, docker) = await PushRigAsync("", ["A", "B"]);
        await using var scope = rig;
        File.WriteAllText(Path.Combine(rig.Work, "awid.toml"), TomlWithEnv("A = \"1\"\nB = \"2\"\nC = \"3\""));

        var exit = await PushAsync(rig, docker, []);

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.DoesNotContain("REMOVE", rig.Err.ToString());
    }

    [Fact]
    public async Task A_push_without_an_env_section_never_touches_variables_and_asks_nothing()
    {
        var (rig, docker) = await PushRigAsync("name = \"app\"\nimage = \"" + FakeGateway.Registry + "/ns/app\"\n", ["A", "B"]);
        await using var scope = rig;

        var exit = await PushAsync(rig, docker, []);

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        var put = rig.Gateway.To("PUT", Item).Single();
        Assert.False(JsonDocument.Parse(put.Body).RootElement.TryGetProperty("envVars", out _));      // nothing sent: the variables stay as they are
    }

    [Fact]
    public async Task An_empty_env_section_removes_everything_and_so_needs_the_same_consent()
    {
        var (rig, docker) = await PushRigAsync("", ["A"]);
        await using var scope = rig;
        File.WriteAllText(Path.Combine(rig.Work, "awid.toml"), TomlWithEnv(""));

        var exit = await PushAsync(rig, docker, []);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("would REMOVE 1", rig.Err.ToString());
    }

    [Fact]
    public async Task When_the_platform_cannot_say_which_variables_exist_an_env_section_still_needs_consent()
    {
        var (rig, docker) = await PushRigAsync("", []);
        await using var scope = rig;
        File.WriteAllText(Path.Combine(rig.Work, "awid.toml"), TomlWithEnv("A = \"1\""));
        rig.Gateway.Deploy = r => r.Method == "GET" && r.Path == "/api/deploy/deployments" ? new GatewayReply(200, "[" + Dep() + "]") : null;   // no envVarNames at all

        var exit = await PushAsync(rig, docker, []);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("could not tell which variables", rig.Err.ToString());
    }

    [Fact]
    public async Task A_first_push_creates_with_its_env_section_and_asks_nothing()
    {
        var (rig, docker) = await PushRigAsync("", []);
        await using var scope = rig;
        File.WriteAllText(Path.Combine(rig.Work, "awid.toml"), TomlWithEnv("A = \"1\""));
        rig.Gateway.Deploy = r => r.Method == "GET" && r.Path == "/api/deploy/deployments" ? new GatewayReply(200, "[]") : r.Method == "POST" && r.Path == "/api/deploy/deployments" ? new GatewayReply(201, Dep()) : null;

        var exit = await PushAsync(rig, docker, []);

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.Single(rig.Gateway.To("POST", "/api/deploy/deployments"));
    }

    [Fact]
    public async Task The_env_flag_on_push_warns_that_values_on_a_command_line_are_kept_by_the_shell()
    {
        var (rig, docker) = await PushRigAsync("name = \"app\"\nimage = \"" + FakeGateway.Registry + "/ns/app\"\n", ["A"]);
        await using var scope = rig;

        await PushAsync(rig, docker, ["--env", "A=1", "--allow-env-removal"]);

        Assert.Contains("command line", rig.Err.ToString());
        Assert.DoesNotContain("A=1", rig.Everything);
    }
}
