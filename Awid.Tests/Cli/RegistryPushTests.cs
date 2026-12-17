using System.Text;
using System.Text.Json;
using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Cli.Deploy;

namespace Awid.Tests.Cli;

/// <summary>
/// <c>awid deploy push</c> end to end against a scripted gateway and a scripted docker: the ORDER of everything (preflight before the build, the credential right before the push,
/// the revoke before the deployment is created), the isolated configuration the push runs in (exactly one auth entry, private permissions, gone afterwards), every failure path
/// (409, throttling, authentication failure and its single retry, "denied", an interrupted push, a failed revoke) and that the temporary credential never reaches an
/// argument, an environment variable other than the isolated config, the user's output or anything after the push.
/// </summary>
public sealed class RegistryPushTests : IAsyncDisposable
{
    private readonly Timeline _timeline = new();
    private readonly FakeDocker _docker;
    private readonly string _work = Path.Combine(Path.GetTempPath(), "awid-push-tests", Guid.NewGuid().ToString("N"));
    private readonly string _tempRoot;
    private readonly string _configDir;
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();
    private FakeGateway _gateway = null!;

    public RegistryPushTests()
    {
        _docker = new FakeDocker(_timeline);
        _tempRoot = Path.Combine(_work, "tmp");
        _configDir = Path.Combine(_work, "cfg");
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_configDir);
    }

    private async Task<RegistryPushTests> StartAsync(string? image = null, bool writeToml = true)
    {
        _gateway = await FakeGateway.StartAsync(_timeline);
        _docker.RepoDigestsJson = JsonSerializer.Serialize(new[] { $"{FakeGateway.Registry}/{_gateway.Namespace}/app@sha256:{new string('a', 64)}" });
        if (writeToml) File.WriteAllText(Path.Combine(_work, "awid.toml"), $"name = \"app\"\nimage = \"{image ?? $"{FakeGateway.Registry}/{_gateway.Namespace}/app"}\"\n");
        return this;
    }

    private string ImageRepository => $"{FakeGateway.Registry}/{_gateway.Namespace}/app";

    private string Digest => $"{ImageRepository}@sha256:{new string('a', 64)}";

    private Task<int> PushAsync(CancellationToken ct = default, Func<string, string?>? environment = null, params string[] extra)
    {
        var env = new Dictionary<string, string> { ["AWID_TOKEN"] = "test-token" };
        var settings = new CliSettings(_configDir, name => env.GetValueOrDefault(name));
        var command = new DeployCommand(_out, _err, settings, _work, _docker, environment ?? (_ => null), _tempRoot);
        return command.RunAsync(CommandLine.Parse(["push", "--gateway", _gateway.BaseUri.ToString(), .. extra]), ct);
    }

    private string Everything => _out.ToString() + _err.ToString();

    private void AssertTheCredentialLeakedNowhere()
    {
        var password = _gateway.Password;
        Assert.DoesNotContain(password, Everything);
        foreach (var call in _docker.Calls)
        {
            Assert.All(call.Arguments, a => Assert.DoesNotContain(password, a));
            Assert.All(call.Environment.Values, v => Assert.DoesNotContain(password, v ?? ""));
        }

        Assert.Empty(Directory.EnumerateDirectories(_tempRoot, IsolatedDockerSession.DirectoryPrefix + "*"));   // the temporary directory is gone
    }

    // ---- the happy path ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_push_follows_the_contracts_order_and_leaves_nothing_behind()
    {
        await StartAsync();

        var exit = await PushAsync();

        Assert.True(exit == ExitCodes.Success, Everything);
        var events = _timeline.Events;
        var preflight = _timeline.IndexOf("gateway GET /api/registry");
        var build = _timeline.IndexOf("docker build");
        var issue = _timeline.IndexOf("gateway POST /api/registry/credentials");
        var push = _timeline.IndexOf("docker push");
        var inspect = _timeline.IndexOf("docker inspect --format");
        var revoke = _timeline.IndexOf("gateway DELETE /api/registry/credentials/");
        var create = _timeline.IndexOf("gateway POST /api/deploy/deployments");
        Assert.True(preflight >= 0 && preflight < build, "preflight comes before the (long) build");
        Assert.True(build < issue, "the credential is requested only after the build, immediately before the push");
        Assert.True(issue < push && push < inspect && inspect < revoke, string.Join(" | ", events));
        Assert.True(revoke < create, "the credential is destroyed before the deployment is created");
        Assert.Contains("Deployment created!", _out.ToString());
        AssertTheCredentialLeakedNowhere();

        var id = Assert.Single(_gateway.IssuedIds);
        var deleted = Assert.Single(_gateway.To("DELETE", "/api/registry/credentials/"));
        Assert.Equal($"/api/registry/credentials/{id}", deleted.Path);                         // our own, by id: never "current"
        Assert.True(deleted.HasCsrf);
        Assert.All(_gateway.Requests, r => Assert.Equal("Bearer test-token", r.Authorization));
        var deployment = JsonDocument.Parse(Assert.Single(_gateway.To("POST", "/api/deploy/deployments")).Body).RootElement;
        Assert.Equal(Digest, deployment.GetProperty("imageRef").GetString());                    // pinned by the digest read back after the push
    }

    [Fact]
    public async Task The_build_runs_in_the_users_own_environment_and_only_the_push_and_inspect_use_the_isolated_configuration()
    {
        await StartAsync();

        await PushAsync();

        Assert.Empty(_docker.Verb("build").Single().Environment);                                // the user's Docker, untouched
        var push = _docker.Verb("push").Single();
        var inspect = _docker.Verb("inspect").Single(c => c.Arguments.Contains("--format"));
        Assert.Equal(push.ConfigDirectory, inspect.ConfigDirectory);
        Assert.NotNull(push.ConfigDirectory);
        Assert.StartsWith(_tempRoot, push.ConfigDirectory);
        Assert.True(push.ConfigDirectoryExisted);
        Assert.Equal("unix:///var/run/docker.sock", push.Environment["DOCKER_HOST"]);            // the user's current daemon, pinned
        Assert.True(push.Environment.ContainsKey("DOCKER_CONTEXT") && push.Environment["DOCKER_CONTEXT"] is null);   // and the context variable removed
    }

    [Fact]
    public async Task The_isolated_configuration_holds_exactly_one_auth_entry_for_the_registry_and_nothing_else()
    {
        await StartAsync();

        await PushAsync();

        var push = _docker.Verb("push").Single();
        using var config = JsonDocument.Parse(push.ConfigJson!);
        Assert.Equal(["auths"], config.RootElement.EnumerateObject().Select(p => p.Name));       // no credsStore, no other setting
        var auths = config.RootElement.GetProperty("auths");
        var entry = Assert.Single(auths.EnumerateObject());
        Assert.Equal(FakeGateway.Registry, entry.Name);
        Assert.Equal(["auth"], entry.Value.EnumerateObject().Select(p => p.Name));
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(entry.Value.GetProperty("auth").GetString()!));
        Assert.Equal($"awid-t-{_gateway.IssuedIds.Single():N}:{_gateway.Password}", decoded);    // the issued username and password
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, push.DirectoryMode);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, push.FileMode);
        }
    }

    [Fact]
    public async Task A_docker_host_the_user_set_is_passed_through_untouched()
    {
        await StartAsync();

        await PushAsync(environment: name => name == "DOCKER_HOST" ? "tcp://build-box:2376" : null);

        var push = _docker.Verb("push").Single();
        Assert.False(push.Environment.ContainsKey("DOCKER_HOST"));
        Assert.False(push.Environment.ContainsKey("DOCKER_CONTEXT"));
        Assert.True(push.Environment.ContainsKey("DOCKER_CONFIG"));
        Assert.Empty(_docker.Verb("context"));                                                   // no need to ask docker which daemon it would use
    }

    [Fact]
    public async Task The_digest_is_the_one_of_the_pushed_repository_not_the_first_one_listed()
    {
        await StartAsync();
        _docker.RepoDigestsJson = JsonSerializer.Serialize(new[]
        {
            $"someone-else.azurecr.io/{_gateway.Namespace}/app@sha256:{new string('b', 64)}",
            $"{FakeGateway.Registry}/{Guid.NewGuid()}/app@sha256:{new string('c', 64)}",
            Digest,
        });

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(Digest, JsonDocument.Parse(_gateway.To("POST", "/api/deploy/deployments").Single().Body).RootElement.GetProperty("imageRef").GetString());
    }

    // ---- preflight --------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("other.azurecr.io/NS/app", "must be in the AWID managed registry")]
    [InlineData("awiddeploy.azurecr.io/not-my-namespace/app", "must be in your own namespace")]
    [InlineData("awiddeploy.azurecr.io/NS/app:v1", "no tag")]
    [InlineData("awiddeploy.azurecr.io/NS", "must look like")]
    public async Task An_image_outside_the_users_namespace_is_refused_before_anything_is_built_or_requested(string template, string expected)
    {
        await StartAsync();
        File.WriteAllText(Path.Combine(_work, "awid.toml"), $"name = \"app\"\nimage = \"{template.Replace("NS", _gateway.Namespace)}\"\n");

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains(expected, _err.ToString());
        Assert.Empty(_docker.Calls);
        Assert.Empty(_gateway.To("POST", "/api/registry/credentials"));
    }

    [Fact]
    public async Task An_awid_toml_that_names_the_registry_by_its_old_address_is_pushed_to_the_public_name()
    {
        await StartAsync();
        _gateway.Status = () => _gateway.Json(200, _gateway.StatusBody().Replace("awiddeploy.azurecr.io", "registry.awid.dev", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(_work, "awid.toml"), $"name = \"app\"\nimage = \"old.azurecr.io/{_gateway.Namespace}/app\"\n");

        await PushAsync();

        Assert.Contains(_docker.Calls, c => string.Join(" ", c.Arguments).Contains($"registry.awid.dev/{_gateway.Namespace}/app", StringComparison.Ordinal));
        Assert.DoesNotContain(_docker.Calls, c => string.Join(" ", c.Arguments).Contains("azurecr.io", StringComparison.Ordinal));
        Assert.DoesNotContain("azurecr.io", _out.ToString() + _err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_deploy_access_or_a_paused_registry_stops_the_push_before_the_build()
    {
        await StartAsync();
        _gateway.Status = () => _gateway.Json(200, _gateway.StatusBody(access: "none"));
        Assert.Equal(ExitCodes.Error, await PushAsync());
        Assert.Contains("needs an active Starter, Pro or Business plan", _err.ToString());

        _gateway.Status = () => _gateway.Json(200, _gateway.StatusBody(access: "payment_due"));   // a failed renewal: refused before the build too
        Assert.Equal(ExitCodes.Error, await PushAsync());
        Assert.Contains("The last payment for your AWID plan did not go through", _err.ToString());

        _gateway.Status = () => _gateway.Json(200, _gateway.StatusBody(paused: true));
        Assert.Equal(ExitCodes.Error, await PushAsync());
        Assert.Contains("paused", _err.ToString());
        Assert.Empty(_docker.Calls);
    }

    [Fact]
    public async Task An_active_credential_is_warned_about_before_the_build_and_the_push_then_stops_with_the_409_explained()
    {
        await StartAsync();
        var activeId = Guid.NewGuid();
        var expires = DateTimeOffset.UtcNow.AddMinutes(20);
        _gateway.Status = () => _gateway.Json(200, _gateway.StatusBody(new { credentialId = activeId, state = "active", createdAt = DateTimeOffset.UtcNow.AddMinutes(10), expiresAt = expires }));
        _gateway.Issue = _ => FakeGateway.Problem(409, "REGISTRY_CREDENTIAL_ACTIVE", "A registry credential is already active.", "1200", new { credentialId = activeId, expiresAt = expires, retryAfterSeconds = 1200 });

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        var error = _err.ToString();
        Assert.Contains("already active", error);
        Assert.Contains(activeId.ToString(), error);
        Assert.Contains("awid deploy registry revoke", error);
        Assert.True(_timeline.IndexOf("docker build") > _timeline.IndexOf("gateway GET /api/registry"));   // the warning came from the preflight, before the long build
        Assert.Empty(_docker.Verb("push"));
        Assert.Empty(_gateway.To("DELETE", "/api/registry/credentials/"));                                   // it is not ours: never revoked, never superseded
        Assert.Equal(1, _gateway.To("POST", "/api/registry/credentials").Count());                           // and not retried
    }

    [Fact]
    public async Task When_the_platform_has_no_credential_service_the_push_uses_the_users_own_docker_login_as_before()
    {
        await StartAsync();
        _gateway.Status = null;   // 404

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Empty(_gateway.To("POST", "/api/registry/credentials"));
        Assert.All(_docker.Calls, c => Assert.Empty(c.Environment));                              // every docker call in the user's own environment
        Assert.Single(_gateway.To("POST", "/api/deploy/deployments"));
    }

    [Fact]
    public async Task A_failed_build_never_requests_a_credential()
    {
        await StartAsync();
        _docker.Handler = (call, _) => Task.FromResult(call.Verb == "build" ? new DockerResult(1, "", "build error") : new DockerResult(0, "", ""));

        Assert.Equal(ExitCodes.Error, await PushAsync());

        Assert.Empty(_gateway.To("POST", "/api/registry/credentials"));
        Assert.Contains("'docker build' failed", _err.ToString());
    }

    // ---- refusals of the credential request -------------------------------------------------------------------------------------

    [Theory]
    [InlineData(429, "REGISTRY_RATE_LIMITED", "3000", "Too many registry credentials", "50 minutes")]
    [InlineData(503, "REGISTRY_PAUSED", "60", "paused", "60 seconds")]
    [InlineData(503, "REGISTRY_CAPACITY", "60", "busy or unavailable", "60 seconds")]
    [InlineData(503, "REGISTRY_UNAVAILABLE", "30", "busy or unavailable", "30 seconds")]
    [InlineData(502, "REGISTRY_ERROR", null, "could not issue", null)]
    [InlineData(403, "EMAIL_NOT_VERIFIED", null, "email address is not verified", null)]
    [InlineData(403, "DEPLOY_ACCESS_REQUIRED", null, "needs an active Starter, Pro or Business plan", null)]
    public async Task A_refused_credential_request_is_explained_with_the_wait_and_never_retried(int status, string code, string? retryAfter, string message, string? wait)
    {
        await StartAsync();
        _gateway.Issue = _ => FakeGateway.Problem(status, code, "server title", retryAfter);

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains(message, _err.ToString());
        if (wait is not null) Assert.Contains(wait, _err.ToString());
        Assert.Equal(1, _gateway.To("POST", "/api/registry/credentials").Count());
        Assert.Empty(_docker.Verb("push"));
        Assert.Empty(Directory.EnumerateDirectories(_tempRoot));
    }

    [Fact]
    public async Task An_unauthenticated_user_is_told_to_log_in()
    {
        await StartAsync();
        _gateway.Status = () => new GatewayReply(401);

        Assert.Equal(ExitCodes.Error, await PushAsync());

        Assert.Contains("awid login", _err.ToString());
        Assert.Empty(_docker.Calls);
    }

    // ---- push failures ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_authentication_failure_revokes_the_credential_requests_exactly_one_new_one_and_retries_the_push_once()
    {
        await StartAsync();
        var pushes = 0;
        _docker.Handler = (call, _) => Task.FromResult(call.Verb == "push" && ++pushes == 1
            ? new DockerResult(1, "", "unauthorized: authentication required, visit https://aka.ms/acr/authorization")
            : call.Verb == "context" ? new DockerResult(0, _docker.ContextJson, "") : call.Verb == "inspect" ? new DockerResult(0, _docker.RepoDigestsJson, "") : new DockerResult(0, "", ""));

        var exit = await PushAsync();

        Assert.True(exit == ExitCodes.Success, Everything);
        Assert.Equal(2, _gateway.IssuedIds.Count);
        var order = _timeline.Events.Where(e => e.StartsWith("gateway POST /api/registry/credentials") || e.StartsWith("gateway DELETE") || e.StartsWith("docker push")).ToList();
        Assert.Equal(
            ["gateway POST /api/registry/credentials", $"docker push {ImageRepository}:latest", "gateway DELETE /api/registry/credentials/" + _gateway.IssuedIds[0],
             "gateway POST /api/registry/credentials", $"docker push {ImageRepository}:latest", "gateway DELETE /api/registry/credentials/" + _gateway.IssuedIds[1]],
            order);
        Assert.Equal(2, _docker.Verb("push").Select(c => c.ConfigDirectory).Distinct().Count());   // a fresh isolated directory for the retry
        AssertTheCredentialLeakedNowhere();
    }

    [Fact]
    public async Task A_second_authentication_failure_is_final_and_nothing_is_left_behind()
    {
        await StartAsync();
        _docker.Handler = (call, _) => Task.FromResult(call.Verb == "push" ? new DockerResult(1, "", "unauthorized: authentication required") : new DockerResult(0, _docker.ContextJson, ""));

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Equal(2, _docker.Verb("push").Count());                                           // one retry, not a loop
        Assert.Equal(2, _gateway.IssuedIds.Count);
        Assert.Equal(2, _gateway.To("DELETE", "/api/registry/credentials/").Count());            // both revoked
        AssertTheCredentialLeakedNowhere();
    }

    [Fact]
    public async Task Access_denied_is_a_namespace_problem_so_it_is_not_retried_and_says_so()
    {
        await StartAsync();
        _docker.Handler = (call, _) => Task.FromResult(call.Verb == "push" ? new DockerResult(1, "", "denied: requested access to the resource is denied") : new DockerResult(0, _docker.ContextJson, ""));

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Single(_docker.Verb("push"));
        Assert.Single(_gateway.IssuedIds);
        Assert.Contains("your own namespace", _err.ToString());
        Assert.Single(_gateway.To("DELETE", "/api/registry/credentials/"));                      // revoked anyway
        AssertTheCredentialLeakedNowhere();
    }

    [Theory]
    [InlineData("push")]
    [InlineData("inspect")]
    public async Task Any_other_failure_still_revokes_the_credential_and_removes_the_directory(string failing)
    {
        await StartAsync();
        _docker.Handler = (call, _) => Task.FromResult(call.Verb == failing && call.Arguments.Count > 0 && (call.Verb == "push" || call.Arguments.Contains("--format"))
            ? new DockerResult(1, "", "boom") : call.Verb == "context" ? new DockerResult(0, _docker.ContextJson, "") : call.Verb == "inspect" ? new DockerResult(0, _docker.RepoDigestsJson, "") : new DockerResult(0, "", ""));

        Assert.Equal(ExitCodes.Error, await PushAsync());

        Assert.Single(_gateway.To("DELETE", "/api/registry/credentials/"));
        Assert.Single(_gateway.IssuedIds);
        Assert.Empty(_gateway.To("POST", "/api/deploy/deployments"));
        AssertTheCredentialLeakedNowhere();
    }

    [Fact]
    public async Task A_push_whose_digest_cannot_be_found_fails_and_cleans_up()
    {
        await StartAsync();
        _docker.RepoDigestsJson = JsonSerializer.Serialize(new[] { $"elsewhere.azurecr.io/x/app@sha256:{new string('d', 64)}", "not-a-digest" });

        Assert.Equal(ExitCodes.Error, await PushAsync());

        Assert.Contains("Could not determine the image digest", _err.ToString());
        Assert.Single(_gateway.To("DELETE", "/api/registry/credentials/"));
        AssertTheCredentialLeakedNowhere();
    }

    [Fact]
    public async Task Ctrl_c_during_the_push_still_revokes_the_credential_and_removes_the_directory()
    {
        await StartAsync();
        using var cts = new CancellationTokenSource();
        _docker.Handler = async (call, token) =>
        {
            if (call.Verb != "push") return new DockerResult(0, call.Verb == "context" ? _docker.ContextJson : "", "");
            cts.Cancel();                                                                         // the user presses Ctrl+C while the image uploads
            await Task.Delay(Timeout.Infinite, token);
            return new DockerResult(0, "", "");
        };

        var exit = await PushAsync(cts.Token);                                                    // a clean exit: no exception reaches Program (it printed a stack trace)

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("Push cancelled. No deployment was created or changed.", _err.ToString());
        Assert.DoesNotContain("Exception", Everything);
        Assert.DoesNotContain("   at ", Everything);
        var deleted = Assert.Single(_gateway.To("DELETE", "/api/registry/credentials/"));       // revoked although the run was cancelled
        Assert.EndsWith(_gateway.IssuedIds.Single().ToString(), deleted.Path);
        Assert.Empty(_gateway.To("POST", "/api/deploy/deployments"));                            // no deployment created
        Assert.Empty(_gateway.Requests.Where(r => r.Method is "PUT" or "PATCH" or "DELETE" && r.Path.StartsWith("/api/deploy/", StringComparison.Ordinal)));   // none changed
        Assert.Empty(_docker.Verb("inspect").Where(c => c.Arguments.Contains("--format")));      // stopped at the upload
        AssertTheCredentialLeakedNowhere();                                                       // includes: the isolated docker config directory is gone
    }

    [Fact]
    public async Task Ctrl_c_during_the_build_exits_cleanly_and_never_requests_a_credential()
    {
        await StartAsync();
        using var cts = new CancellationTokenSource();
        _docker.Handler = async (call, token) =>
        {
            if (call.Verb != "build") return new DockerResult(0, call.Verb == "context" ? _docker.ContextJson : "", "");
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return new DockerResult(0, "", "");
        };

        var exit = await PushAsync(cts.Token);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("Push cancelled.", _err.ToString());
        Assert.DoesNotContain("Exception", Everything);
        Assert.Empty(_gateway.To("POST", "/api/registry/credentials"));
        Assert.Empty(_gateway.To("POST", "/api/deploy/deployments"));
    }

    [Fact]
    public async Task Ctrl_c_while_the_create_request_is_in_flight_does_not_claim_nothing_happened()
    {
        await StartAsync();
        using var cts = new CancellationTokenSource();
        _gateway.Deploy = r => r.Method == "POST" ? new GatewayReply(201, "{}", Delay: TimeSpan.FromSeconds(30)) : null;

        var push = PushAsync(cts.Token);
        for (var i = 0; i < 200 && !_gateway.To("POST", "/api/deploy/deployments").Any(); i++) await Task.Delay(25);
        cts.Cancel();
        var exit = await push;

        Assert.Equal(ExitCodes.Error, exit);
        Assert.DoesNotContain("Push cancelled", _err.ToString());
        Assert.Contains("was already sent and may have succeeded", _err.ToString());
        Assert.Single(_gateway.To("POST", "/api/deploy/deployments"));                           // never sent twice
        AssertTheCredentialLeakedNowhere();
    }

    [Theory]
    [InlineData(new[] { "http", "3000" }, "Stopping tunnel...")]
    [InlineData(new[] { "deploy", "push" }, null)]
    [InlineData(new[] { "login" }, null)]
    [InlineData(new string[0], null)]
    public void The_first_ctrl_c_says_stopping_tunnel_only_for_a_tunnel(string[] args, string? expected) =>
        Assert.Equal(expected, CliApp.InterruptNotice(args));

    [Fact]
    public async Task An_unexpected_exception_in_the_middle_of_the_push_is_cleaned_up_too()
    {
        await StartAsync();
        _docker.Handler = (call, _) => call.Verb == "push" ? throw new InvalidOperationException("the docker runner broke") : Task.FromResult(new DockerResult(0, call.Verb == "context" ? _docker.ContextJson : "", ""));

        await Assert.ThrowsAsync<InvalidOperationException>(() => PushAsync());

        Assert.Single(_gateway.To("DELETE", "/api/registry/credentials/"));
        Assert.Empty(Directory.EnumerateDirectories(_tempRoot, IsolatedDockerSession.DirectoryPrefix + "*"));
    }

    [Fact]
    public async Task If_the_revoke_cannot_be_confirmed_the_user_is_told_when_the_credential_expires_and_how_to_remove_it_and_the_deployment_still_proceeds()
    {
        await StartAsync();
        _gateway.Revoke = _ => new GatewayReply(503);

        var exit = await PushAsync();

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("could not revoke", _err.ToString());
        Assert.Contains("awid deploy registry revoke", _err.ToString());
        Assert.Single(_gateway.To("POST", "/api/deploy/deployments"));
        Assert.Empty(Directory.EnumerateDirectories(_tempRoot, IsolatedDockerSession.DirectoryPrefix + "*"));   // the directory is gone regardless
    }

    // ---- TLS endpoints ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_tls_docker_endpoint_falls_back_to_login_with_the_password_on_stdin_and_logs_out_at_the_end_with_a_warning()
    {
        await StartAsync();
        _docker.ContextJson = """[{"Name":"remote","Endpoints":{"docker":{"Host":"tcp://build-box:2376"}},"TLSMaterial":{"docker":["ca.pem","cert.pem","key.pem"]}}]""";

        var exit = await PushAsync();

        Assert.True(exit == ExitCodes.Success, Everything);
        Assert.Contains("TLS", _err.ToString());
        var login = Assert.Single(_docker.Verb("login"));
        Assert.Equal(_gateway.Password, login.Stdin);                                            // on standard input...
        Assert.Contains("--password-stdin", login.Arguments);
        Assert.DoesNotContain(_gateway.Password, string.Join(' ', login.Arguments));             // ...never an argument
        Assert.Single(_docker.Verb("logout"));
        Assert.True(_timeline.IndexOf("docker logout") > _timeline.IndexOf("docker inspect --format"));
        Assert.All(_docker.Verb("push"), c => Assert.False(c.Environment.ContainsKey("DOCKER_CONFIG")));
        Assert.DoesNotContain(_gateway.Password, Everything);
        Assert.Single(_gateway.To("DELETE", "/api/registry/credentials/"));
    }

    // ---- leftovers --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_push_removes_stale_directories_of_killed_earlier_pushes_but_not_fresh_ones_or_other_directories()
    {
        await StartAsync();
        var stale = Path.Combine(_tempRoot, IsolatedDockerSession.DirectoryPrefix + "stale");
        var fresh = Path.Combine(_tempRoot, IsolatedDockerSession.DirectoryPrefix + "fresh");
        var other = Path.Combine(_tempRoot, "unrelated");
        foreach (var d in new[] { stale, fresh, other }) Directory.CreateDirectory(d);
        Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-3));
        Directory.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddHours(-3));

        await PushAsync();

        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(fresh));
        Assert.True(Directory.Exists(other));
    }

    // ---- the registry subcommands -----------------------------------------------------------------------------------------------

    private Task<int> RegistryAsync(string action)
    {
        var settings = new CliSettings(_configDir, name => name == "AWID_TOKEN" ? "test-token" : null);
        return new DeployCommand(_out, _err, settings, _work, _docker, _ => null, _tempRoot).RunAsync(CommandLine.Parse(["registry", action, "--gateway", _gateway.BaseUri.ToString()]), CancellationToken.None);
    }

    [Fact]
    public async Task Registry_status_shows_the_namespace_access_the_credential_and_usage()
    {
        await StartAsync();
        _gateway.Status = () => _gateway.Json(200, _gateway.StatusBody(new { credentialId = Guid.NewGuid(), state = "active", createdAt = DateTimeOffset.UtcNow, expiresAt = DateTimeOffset.UtcNow.AddMinutes(25) }));

        var exit = await RegistryAsync("status");

        Assert.Equal(ExitCodes.Success, exit);
        var text = _out.ToString();
        Assert.Contains(_gateway.Namespace, text);
        Assert.Contains($"{FakeGateway.Registry}/{_gateway.Namespace}/<name>", text);
        Assert.Contains("beta", text);
        Assert.Contains("active", text);
        Assert.Contains("0 of 6", text);
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_docker.Calls);
    }

    [Fact]
    public async Task Registry_revoke_removes_the_current_credential_and_is_calm_when_there_is_none()
    {
        await StartAsync();

        Assert.Equal(ExitCodes.Success, await RegistryAsync("revoke"));
        Assert.Contains("was revoked", _out.ToString());
        Assert.Equal("/api/registry/credentials/current", Assert.Single(_gateway.To("DELETE", "/api/registry/credentials/")).Path);

        _gateway.Revoke = _ => FakeGateway.Problem(404, "REGISTRY_CREDENTIAL_NOT_FOUND", "No such registry credential.");
        Assert.Equal(ExitCodes.Success, await RegistryAsync("revoke"));
        Assert.Contains("no active registry credential", _out.ToString());
    }

    [Fact]
    public async Task An_unknown_registry_action_is_a_usage_error()
    {
        await StartAsync();

        Assert.Equal(ExitCodes.Usage, await RegistryAsync("delete-everything"));
    }

    public async ValueTask DisposeAsync()
    {
        if (_gateway is not null) await _gateway.DisposeAsync();
        if (Directory.Exists(_work)) Directory.Delete(_work, recursive: true);
    }
}
