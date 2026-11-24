using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Awid.Cli.Deploy;

namespace Awid.Tests.Cli;

/// <summary>The CLI's registry building blocks on their own: which Docker daemon is meant, the isolated configuration, the HTTP client, digest selection, the messages, and the real process runner.</summary>
public sealed class RegistryCliComponentsTests : IAsyncDisposable
{
    private readonly Timeline _timeline = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "awid-cli-components", Guid.NewGuid().ToString("N"));

    public RegistryCliComponentsTests() => Directory.CreateDirectory(_root);

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        return ValueTask.CompletedTask;
    }

    // ---- DockerEndpointResolver -----------------------------------------------------------------------------------------------

    private async Task<(DockerEndpoint Endpoint, FakeDocker Docker)> ResolveAsync(string contextJson, int exit = 0, string? dockerHost = null)
    {
        var docker = new FakeDocker(_timeline) { ContextJson = contextJson, Handler = (call, _) => Task.FromResult(new DockerResult(exit, contextJson, "")) };
        var endpoint = await new DockerEndpointResolver(docker, name => name == "DOCKER_HOST" ? dockerHost : null).ResolveAsync(default);
        return (endpoint, docker);
    }

    private static string Context(string host, bool tls = false) => JsonSerializer.Serialize(new[]
    {
        new
        {
            Name = "c",
            Endpoints = new { docker = new { Host = host } },
            TLSMaterial = tls ? new Dictionary<string, string[]> { ["docker"] = ["ca.pem", "cert.pem", "key.pem"] } : new Dictionary<string, string[]>(),
        },
    });

    [Theory]
    [InlineData("unix:///var/run/docker.sock")]
    [InlineData("npipe:////./pipe/docker_engine")]
    [InlineData("ssh://user@build-box")]
    [InlineData("tcp://build-box:2375")]
    public async Task A_context_that_needs_nothing_from_the_users_configuration_is_pinned(string host)
    {
        var (endpoint, docker) = await ResolveAsync(Context(host));

        Assert.Equal(new DockerEndpoint(DockerEndpointKind.Pinned, host), endpoint);
        Assert.Equal(["context", "inspect"], Assert.Single(docker.Calls).Arguments);
        Assert.Empty(Assert.Single(docker.Calls).Environment);   // asked in the user's own environment, changing nothing
    }

    [Fact]
    public async Task A_tls_context_whose_certificates_live_in_the_users_configuration_needs_that_configuration()
    {
        var (endpoint, _) = await ResolveAsync(Context("tcp://build-box:2376", tls: true));

        Assert.Equal(new DockerEndpoint(DockerEndpointKind.NeedsUserConfig, "tcp://build-box:2376"), endpoint);
    }

    [Fact]
    public async Task An_explicit_docker_host_is_inherited_and_docker_is_not_even_asked()
    {
        var (endpoint, docker) = await ResolveAsync(Context("unix:///x"), dockerHost: "tcp://elsewhere:2376");

        Assert.Equal(DockerEndpointKind.Inherit, endpoint.Kind);
        Assert.Empty(docker.Calls);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""[{"Name":"c"}]""")]
    [InlineData("""[{"Endpoints":{"docker":{"Host":""}}}]""")]
    [InlineData("""[{"Endpoints":{"docker":{"Host":"weird://x"}}}]""")]
    public async Task Anything_unreadable_is_inherited_so_docker_itself_reports_the_problem(string json)
    {
        var (endpoint, _) = await ResolveAsync(json);

        Assert.Equal(DockerEndpointKind.Inherit, endpoint.Kind);
    }

    [Fact]
    public async Task A_docker_that_cannot_be_run_is_inherited()
    {
        var (endpoint, _) = await ResolveAsync("", exit: -1);

        Assert.Equal(DockerEndpointKind.Inherit, endpoint.Kind);
    }

    // ---- IsolatedDockerSession --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_session_writes_one_auth_entry_survives_hostile_characters_and_deletes_everything_on_dispose()
    {
        const string registry = "awiddeploy.azurecr.io";
        const string password = "p\"a\\ss/é€'{}";
        await using var session = IsolatedDockerSession.Create(registry, "awid-t-abc", password, new DockerEndpoint(DockerEndpointKind.Inherit), _root);
        var directory = session.ConfigDirectory!;

        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "config.json")));
        var entry = Assert.Single(config.RootElement.GetProperty("auths").EnumerateObject());
        Assert.Equal(registry, entry.Name);
        Assert.Equal("awid-t-abc:" + password, Encoding.UTF8.GetString(Convert.FromBase64String(entry.Value.GetProperty("auth").GetString()!)));
        Assert.Equal(directory, session.Environment.Overrides["DOCKER_CONFIG"]);
        Assert.Equal(Path.GetFullPath(_root), Path.GetDirectoryName(directory));
        Assert.StartsWith(IsolatedDockerSession.DirectoryPrefix, Path.GetFileName(directory));
        Assert.DoesNotContain(password, directory);                                       // never in a path
        Assert.Single(Directory.GetFiles(directory));                                     // nothing but config.json

        await session.DisposeAsync();
        Assert.False(Directory.Exists(directory));
        Assert.Null(session.CleanupWarning);
        await session.DisposeAsync();                                                     // idempotent
    }

    [Fact]
    public async Task A_pinned_endpoint_sets_the_host_and_removes_the_context_while_an_inherited_one_changes_only_the_config()
    {
        await using var pinned = IsolatedDockerSession.Create("r.azurecr.io", "u", "p", new DockerEndpoint(DockerEndpointKind.Pinned, "ssh://me@box"), _root);
        await using var inherited = IsolatedDockerSession.Create("r.azurecr.io", "u", "p", new DockerEndpoint(DockerEndpointKind.Inherit), _root);

        Assert.Equal("ssh://me@box", pinned.Environment.Overrides["DOCKER_HOST"]);
        Assert.Null(pinned.Environment.Overrides["DOCKER_CONTEXT"]);
        Assert.True(pinned.Environment.Overrides.ContainsKey("DOCKER_CONTEXT"));          // present-with-null means "remove it"
        Assert.Equal(["DOCKER_CONFIG"], inherited.Environment.Overrides.Keys);
    }

    [Fact]
    public async Task Two_sessions_never_share_a_directory()
    {
        await using var a = IsolatedDockerSession.Create("r", "u", "p", new DockerEndpoint(DockerEndpointKind.Inherit), _root);
        await using var b = IsolatedDockerSession.Create("r", "u", "p", new DockerEndpoint(DockerEndpointKind.Inherit), _root);

        Assert.NotEqual(a.ConfigDirectory, b.ConfigDirectory);
    }

    [Fact]
    public void Sweeping_removes_only_old_directories_with_the_prefix()
    {
        var old = Path.Combine(_root, IsolatedDockerSession.DirectoryPrefix + "old");
        var young = Path.Combine(_root, IsolatedDockerSession.DirectoryPrefix + "young");
        var other = Path.Combine(_root, "keep-me");
        foreach (var d in new[] { old, young, other }) Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(old, "config.json"), "{}");
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));
        Directory.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddHours(-2));

        Assert.Equal(1, IsolatedDockerSession.SweepStale(TimeSpan.FromHours(1), _root));

        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(young));
        Assert.True(Directory.Exists(other));
        Assert.Equal(0, IsolatedDockerSession.SweepStale(TimeSpan.FromHours(1), Path.Combine(_root, "does-not-exist")));   // a missing folder is not an error
    }

    [Fact]
    public async Task A_directory_that_cannot_be_deleted_is_reported_with_its_path_not_hidden()
    {
        if (!OperatingSystem.IsWindows()) return;   // only Windows refuses to delete a file that another handle holds open
        var session = IsolatedDockerSession.Create("r", "u", "p", new DockerEndpoint(DockerEndpointKind.Inherit), _root);
        using (new FileStream(Path.Combine(session.ConfigDirectory!, "config.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await session.DisposeAsync();
            Assert.Contains(session.ConfigDirectory!, session.CleanupWarning);
            Assert.DoesNotContain("p", session.CleanupWarning!.Split(' ').Where(w => w == "p"));
        }
    }

    [Fact]
    public void The_issued_credential_hides_its_password_from_every_string_form()
    {
        var credential = new IssuedRegistryCredential(Guid.NewGuid(), "r.azurecr.io", "awid-t-1", "super-secret-pw", DateTimeOffset.UtcNow, "r.azurecr.io/u");

        Assert.DoesNotContain("super-secret-pw", credential.ToString());
        Assert.DoesNotContain("super-secret-pw", $"{credential}");
        Assert.Contains("***", credential.ToString());
    }

    // ---- digest selection and messages ------------------------------------------------------------------------------------------

    private static string D(char c) => new(c, 64);

    [Fact]
    public void Only_a_digest_of_exactly_the_pushed_repository_is_selected()
    {
        const string repo = "r.azurecr.io/u/app";

        Assert.Equal($"{repo}@sha256:{D('a')}", RegistryPusher.SelectDigest(JsonSerializer.Serialize(new[] { $"other.io/u/app@sha256:{D('b')}", $"{repo}@sha256:{D('a')}" }), repo));
        Assert.Equal($"{repo}@sha256:{D('a')}", RegistryPusher.SelectDigest(JsonSerializer.Serialize(new[] { $"{repo}@sha256:{D('a')}", $"{repo}@sha256:{D('a')}" }), repo));   // the same digest twice is one digest
        Assert.Equal($"R.AzureCR.io/u/app@sha256:{D('a')}", RegistryPusher.SelectDigest(JsonSerializer.Serialize(new[] { $"R.AzureCR.io/u/app@sha256:{D('a')}" }), repo));        // host case does not matter
        Assert.Null(RegistryPusher.SelectDigest(JsonSerializer.Serialize(new[] { $"{repo}@sha256:{D('a')}", $"{repo}@sha256:{D('b')}" }), repo));                               // two different digests: ambiguous
        Assert.Null(RegistryPusher.SelectDigest(JsonSerializer.Serialize(new[] { $"{repo}2/x@sha256:{D('a')}" }), repo));                                                        // a longer repository name is a different repository
        Assert.Null(RegistryPusher.SelectDigest(JsonSerializer.Serialize(new[] { $"{repo}@sha256:{new string('a', 63)}" }), repo));
        Assert.Null(RegistryPusher.SelectDigest(JsonSerializer.Serialize(new[] { $"{repo}@sha256:{D('A')}" }), repo));                                                           // upper-case hex is not what docker prints
        Assert.Null(RegistryPusher.SelectDigest("[null]", repo));
        Assert.Null(RegistryPusher.SelectDigest("null", repo));
        Assert.Null(RegistryPusher.SelectDigest("<no value>", repo));
        Assert.Null(RegistryPusher.SelectDigest("[]", repo));
    }

    [Theory]
    [InlineData("unauthorized: authentication required", true)]
    [InlineData("error: Unauthorized", true)]
    [InlineData("denied: requested access to the resource is denied", false)]
    [InlineData("unauthorized: denied: requested access to the resource is denied", false)]
    [InlineData("net/http: TLS handshake timeout", false)]
    [InlineData("", false)]
    public void Only_an_authentication_failure_a_new_credential_could_fix_is_retried(string stderr, bool expected) =>
        Assert.Equal(expected, RegistryPusher.IsAuthenticationFailure(stderr));

    [Fact]
    public void Refusals_are_explained_in_plain_words_with_the_wait_and_never_with_a_password()
    {
        var active = RegistryPusher.Explain(new RegistryApiException("REGISTRY_CREDENTIAL_ACTIVE", 409, "t", null, Guid.Parse("11111111-2222-3333-4444-555555555555"), DateTimeOffset.UtcNow.AddMinutes(9)));
        Assert.Contains("11111111-2222-3333-4444-555555555555", active);
        Assert.Contains("awid deploy registry revoke", active);
        Assert.Contains("still being created", RegistryPusher.Explain(new RegistryApiException("REGISTRY_CREDENTIAL_ACTIVE", 409, "t")));
        Assert.Contains("50 minutes", RegistryPusher.Explain(new RegistryApiException("REGISTRY_RATE_LIMITED", 429, "t", TimeSpan.FromMinutes(50))));
        Assert.Contains("1 seconds", RegistryPusher.Explain(new RegistryApiException("REGISTRY_RATE_LIMITED", 429, "t", TimeSpan.FromMilliseconds(100))));
        Assert.Contains("a little while", RegistryPusher.Explain(new RegistryApiException("REGISTRY_RATE_LIMITED", 429, "t")));
        Assert.Equal("some server title", RegistryPusher.Explain(new RegistryApiException("SOMETHING_NEW", 400, "some server title")));
    }

    // ---- RegistryApiClient ------------------------------------------------------------------------------------------------------

    private async Task<(RegistryApiClient Client, FakeGateway Gateway)> ClientAsync(TimeSpan? issue = null, TimeSpan? other = null)
    {
        var gateway = await FakeGateway.StartAsync(_timeline);
        var http = new HttpClient { BaseAddress = gateway.BaseUri, Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "tok");
        return (new RegistryApiClient(http, issue, other), gateway);
    }

    [Fact]
    public async Task The_client_sends_the_bearer_token_the_csrf_header_on_mutations_and_parses_every_answer()
    {
        var (client, gateway) = await ClientAsync();
        await using var _ = gateway;

        var status = await client.GetStatusAsync(default);
        var issued = await client.IssueAsync(default);
        var revokedOwn = await client.RevokeAsync(issued.CredentialId, default);
        var revokedCurrent = await client.RevokeAsync(null, default);

        Assert.Equal((FakeGateway.Registry, gateway.Namespace, "beta", 6, 0, 30), (status!.Registry, status.Namespace, status.Access, status.LimitPerHour, status.UsedLastHour, status.CredentialLifetimeMinutes));
        Assert.Null(status.ActiveCredential);
        Assert.Equal((gateway.Password, $"awid-t-{issued.CredentialId:N}", $"{FakeGateway.Registry}/{gateway.Namespace}"), (issued.Password, issued.Username, issued.RepositoryPrefix));
        Assert.True(revokedOwn && revokedCurrent);
        Assert.All(gateway.Requests, r => Assert.Equal("Bearer tok", r.Authorization));
        Assert.Equal([false, true, true, true], gateway.Requests.Select(r => r.HasCsrf));      // GET without, the three mutations with
        Assert.Equal(["/api/registry", "/api/registry/credentials", $"/api/registry/credentials/{issued.CredentialId}", "/api/registry/credentials/current"], gateway.Requests.Select(r => r.Path));
    }

    [Fact]
    public async Task A_404_status_means_no_credential_service_and_a_404_revoke_means_nothing_to_revoke()
    {
        var (client, gateway) = await ClientAsync();
        await using var _ = gateway;
        gateway.Status = null;
        gateway.Revoke = _ => FakeGateway.Problem(404, "REGISTRY_CREDENTIAL_NOT_FOUND", "none");

        Assert.Null(await client.GetStatusAsync(default));
        Assert.False(await client.RevokeAsync(null, default));
    }

    [Fact]
    public async Task Problems_carry_their_code_status_wait_and_the_credential_in_the_way()
    {
        var (client, gateway) = await ClientAsync();
        await using var _ = gateway;
        var id = Guid.NewGuid();
        var expires = DateTimeOffset.UtcNow.AddMinutes(20);
        gateway.Issue = _ => FakeGateway.Problem(409, "REGISTRY_CREDENTIAL_ACTIVE", "already", "1200", new { credentialId = id, expiresAt = expires });

        var e = await Assert.ThrowsAsync<RegistryApiException>(() => client.IssueAsync(default));

        Assert.Equal(("REGISTRY_CREDENTIAL_ACTIVE", 409, TimeSpan.FromSeconds(1200), id), (e.Code, e.StatusCode, e.RetryAfter, e.CredentialId));
        Assert.Equal(expires.ToUnixTimeSeconds(), e.ExpiresAt!.Value.ToUnixTimeSeconds());
        Assert.Equal("already", e.Message);
    }

    [Theory]
    [InlineData(401, "UNAUTHENTICATED")]
    [InlineData(500, "UNKNOWN")]
    public async Task Unstructured_failures_are_still_a_registry_exception_with_a_safe_message(int status, string code)
    {
        var (client, gateway) = await ClientAsync();
        await using var _ = gateway;
        gateway.Issue = _ => new GatewayReply(status, "<html>secret stack trace pw-123</html>");

        var e = await Assert.ThrowsAsync<RegistryApiException>(() => client.IssueAsync(default));

        Assert.Equal(code, e.Code);
        Assert.DoesNotContain("pw-123", e.Message);
        Assert.DoesNotContain("<html>", e.Message);
    }

    [Fact]
    public async Task A_201_that_is_not_understood_never_echoes_its_body_because_it_holds_the_password()
    {
        var (client, gateway) = await ClientAsync();
        await using var _ = gateway;
        gateway.Issue = _ => new GatewayReply(201, """{"credentialId":"not-a-guid","password":"my-real-password"}""");

        var e = await Assert.ThrowsAsync<RegistryApiException>(() => client.IssueAsync(default));

        Assert.DoesNotContain("my-real-password", e.ToString());
    }

    [Fact]
    public async Task A_slow_platform_times_out_with_a_clear_error_and_the_users_cancellation_is_not_mistaken_for_it()
    {
        var (client, gateway) = await ClientAsync(issue: TimeSpan.FromMilliseconds(200));
        await using var _ = gateway;
        gateway.Issue = _ => new GatewayReply(201, "{}", Delay: TimeSpan.FromSeconds(5));

        var timedOut = await Assert.ThrowsAsync<RegistryApiException>(() => client.IssueAsync(default));
        Assert.Equal("TIMEOUT", timedOut.Code);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.IssueAsync(cts.Token));
    }

    [Fact]
    public async Task An_unreachable_platform_is_an_error_not_a_crash()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:1"), Timeout = TimeSpan.FromSeconds(5) };

        var e = await Assert.ThrowsAsync<RegistryApiException>(() => new RegistryApiClient(http).GetStatusAsync(default));

        Assert.Equal("UNREACHABLE", e.Code);
    }

    // ---- the real process runner ------------------------------------------------------------------------------------------------

    private static (string Exe, string[] Args) Shell(string unix, string windows) =>
        OperatingSystem.IsWindows() ? ("cmd", ["/c", windows]) : ("sh", ["-c", unix]);

    [Fact]
    public async Task The_real_runner_captures_output_applies_and_removes_environment_variables_and_feeds_stdin()
    {
        var (exe, args) = Shell("echo out-$AWID_T; echo err-$AWID_REMOVED 1>&2; exit 7", "echo out-%AWID_T%& echo err-%AWID_REMOVED% 1>&2& exit /b 7");
        Environment.SetEnvironmentVariable("AWID_REMOVED", "present");
        try
        {
            var env = new DockerEnvironment(new Dictionary<string, string?> { ["AWID_T"] = "set-by-test", ["AWID_REMOVED"] = null });
            var seenOut = new StringWriter();
            var seenErr = new StringWriter();

            var result = await new ProcessDockerRunner(exe).RunAsync(args, env, seenOut, seenErr, null, default);

            Assert.Equal(7, result.ExitCode);
            Assert.Contains("out-set-by-test", result.Stdout);
            Assert.Contains("out-set-by-test", seenOut.ToString());                          // teed as it arrived
            Assert.DoesNotContain("present", result.Stderr);                                  // the removal worked
            Assert.Contains("err-", result.Stderr);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWID_REMOVED", null);
        }

        var (cat, catArgs) = OperatingSystem.IsWindows() ? ("findstr", new[] { "^" }) : ("cat", Array.Empty<string>());
        var echoed = await new ProcessDockerRunner(cat).RunAsync(catArgs, DockerEnvironment.Inherit, null, null, "from-stdin\n", default);
        Assert.Contains("from-stdin", echoed.Stdout);
    }

    [Fact]
    public async Task A_missing_executable_is_a_result_with_an_explanation_not_an_exception()
    {
        var errors = new StringWriter();

        var result = await new ProcessDockerRunner("awid-no-such-docker-binary").RunAsync(["info"], DockerEnvironment.Inherit, null, errors, null, default);

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("on your PATH", errors.ToString());
    }

    [Fact]
    public async Task Cancelling_kills_the_process_and_returns_promptly()
    {
        var (exe, args) = OperatingSystem.IsWindows() ? ("ping", new[] { "-n", "30", "127.0.0.1" }) : ("sleep", new[] { "30" });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ProcessDockerRunner(exe).RunAsync(args, DockerEnvironment.Inherit, null, null, null, cts.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }
}
