using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Cli.Deploy;

namespace Awid.Tests.Cli;

/// <summary>
/// Tests for <c>awid deploy</c> subcommands — input validation, argument parsing,
/// and help text. These tests do not make real HTTP calls.
/// </summary>
public sealed class DeployCommandTests : IDisposable
{
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "awid-tests-deploy", Guid.NewGuid().ToString("N"));
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    private CliSettings Settings(string? token = null)
    {
        var env = new Dictionary<string, string>();
        if (token is not null)
            env["AWID_TOKEN"] = token;
        var settings = new CliSettings(_configDir, name => env.GetValueOrDefault(name));
        return settings;
    }

    private Task<int> RunAsync(params string[] args) =>
        new CliApp(_out, _err, Settings("test-token"), openBrowser: _ => false).RunAsync(args, CancellationToken.None);

    /// <summary>
    /// Runs an 'awid deploy' subcommand with an explicit working directory.
    /// Avoids mutating the process-global Directory.GetCurrentDirectory(), which would race
    /// with other test classes running in parallel.
    /// </summary>
    private Task<int> RunDeployAsync(string workingDirectory, params string[] subArgs)
    {
        var cmd = new Awid.Cli.Deploy.DeployCommand(_out, _err, Settings("test-token"), workingDirectory);
        var args = new[] { "deploy" }.Concat(subArgs).ToArray();
        // Parse as CliApp does: skip "deploy", parse the rest
        var parsed = CommandLine.Parse(args[1..]);
        return cmd.RunAsync(parsed, CancellationToken.None);
    }

    public void Dispose()
    {
        if (Directory.Exists(_configDir))
            Directory.Delete(_configDir, recursive: true);
    }

    // ---- Help text -----------------------------------------------------------------------

    [Fact]
    public async Task Deploy_with_no_subcommand_shows_help_and_returns_Usage()
    {
        var code = await RunAsync("deploy");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("awid deploy", _out.ToString());
    }

    [Fact]
    public async Task Deploy_help_flag_shows_help_and_returns_Success()
    {
        var code = await RunAsync("deploy", "--help");
        Assert.Equal(ExitCodes.Success, code);
        Assert.Contains("awid deploy", _out.ToString());
    }

    // ---- CommandLine extension -----------------------------------------------------------

    [Fact]
    public void CommandLine_GetAll_returns_all_values_for_repeatable_option()
    {
        var cmd = CommandLine.Parse(["--env", "A=1", "--env", "B=2", "--env", "C=3"]);
        var all = cmd.GetAll("env");
        Assert.Equal(["A=1", "B=2", "C=3"], all);
    }

    [Fact]
    public void CommandLine_Get_returns_first_value_for_repeatable_option()
    {
        var cmd = CommandLine.Parse(["--env", "A=1", "--env", "B=2"]);
        Assert.Equal("A=1", cmd.Get("env"));
    }

    [Fact]
    public void CommandLine_GetAll_returns_empty_for_absent_option()
    {
        var cmd = CommandLine.Parse(["--name", "foo"]);
        Assert.Empty(cmd.GetAll("env"));
    }

    [Fact]
    public void CommandLine_forwarding_constructor_copies_positionals_and_options()
    {
        var parent = CommandLine.Parse(["create", "--name", "myapp", "--image", "img@sha256:0000000000000000000000000000000000000000000000000000000000000000"]);
        // Simulate sub-dispatch: positionals after index 0
        var sub = new CommandLine(parent.Positionals.Skip(1), parent.Options);
        Assert.Empty(sub.Positionals); // "create" was skipped
        Assert.Equal("myapp", sub.Get("name"));
        Assert.Equal("img@sha256:0000000000000000000000000000000000000000000000000000000000000000", sub.Get("image"));
    }

    // ---- Create validation ---------------------------------------------------------------

    [Fact]
    public async Task Create_without_name_returns_Usage()
    {
        var code = await RunAsync("deploy", "create", "--image", "registry/app@sha256:0000000000000000000000000000000000000000000000000000000000000000");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--name is required", _err.ToString());
    }

    [Fact]
    public async Task Create_without_image_returns_Usage()
    {
        var code = await RunAsync("deploy", "create", "--name", "myapp");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--image is required", _err.ToString());
    }

    [Fact]
    public async Task Create_with_mutable_tag_image_returns_Usage()
    {
        var code = await RunAsync("deploy", "create", "--name", "myapp", "--image", "registry/app:latest");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("digest", _err.ToString());
    }

    [Fact]
    public async Task Create_with_invalid_name_too_short_returns_Usage()
    {
        var code = await RunAsync("deploy", "create", "--name", "ab", "--image", "reg/app@sha256:0000000000000000000000000000000000000000000000000000000000000000");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--name must be", _err.ToString());
    }

    [Fact]
    public async Task Create_with_invalid_name_uppercase_returns_Usage()
    {
        var code = await RunAsync("deploy", "create", "--name", "MyApp", "--image", "reg/app@sha256:0000000000000000000000000000000000000000000000000000000000000000");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--name must be", _err.ToString());
    }

    [Fact]
    public async Task Create_with_invalid_port_returns_Usage()
    {
        var code = await RunAsync("deploy", "create", "--name", "myapp", "--image", "reg/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "--port", "99999");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--port", _err.ToString());
    }

    [Fact]
    public async Task Create_with_invalid_env_format_returns_Usage()
    {
        var code = await RunAsync("deploy", "create", "--name", "myapp", "--image", "reg/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "--env", "NOEQUALS");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("KEY=VALUE", _err.ToString());
        // The error message must NOT echo the value back (it could be a secret passed as =secret).
        Assert.DoesNotContain("NOEQUALS", _err.ToString());
    }

    [Fact]
    public async Task Create_with_empty_key_env_does_not_echo_secret_value()
    {
        // --env =secret has an empty key; the value must NOT appear in any output.
        var code = await RunAsync("deploy", "create", "--name", "myapp", "--image", "reg/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "--env", "=supersecretvalue");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.DoesNotContain("supersecretvalue", _err.ToString());
        Assert.DoesNotContain("supersecretvalue", _out.ToString());
    }

    [Fact]
    public async Task Create_with_invalid_health_path_returns_Usage()
    {
        var code = await RunAsync("deploy", "create", "--name", "myapp", "--image", "reg/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "--health-path", "noslash");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--health-path must start with '/'", _err.ToString());
    }

    [Fact]
    public async Task Create_unknown_option_returns_Usage()
    {
        var code = await RunAsync("deploy", "create", "--name", "myapp", "--image", "reg/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "--unknown-flag", "val");
        Assert.Equal(ExitCodes.Usage, code);
    }

    // ---- Not-logged-in -------------------------------------------------------------------

    [Fact]
    public async Task Deploy_list_without_token_returns_error()
    {
        var app = new CliApp(_out, _err, Settings(token: null), openBrowser: _ => false);
        var code = await app.RunAsync(["deploy", "list"], CancellationToken.None);
        Assert.Equal(ExitCodes.Error, code);
        Assert.Contains("Not logged in", _err.ToString());
    }

    // ---- Status / Delete arg validation --------------------------------------------------

    [Fact]
    public async Task Status_without_id_returns_Usage()
    {
        var code = await RunAsync("deploy", "status");
        Assert.Equal(ExitCodes.Usage, code);
    }

    [Fact]
    public async Task Delete_without_id_returns_Usage()
    {
        var code = await RunAsync("deploy", "delete");
        Assert.Equal(ExitCodes.Usage, code);
    }

    // ---- Unknown subcommand --------------------------------------------------------------

    [Fact]
    public async Task Unknown_subcommand_returns_Usage()
    {
        var code = await RunAsync("deploy", "frobnicate");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("Unknown deploy subcommand", _err.ToString());
    }

    // ---- init ---------------------------------------------------------------------------

    [Fact]
    public async Task Init_creates_awid_toml_in_working_directory()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "awid-init-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var code = await RunDeployAsync(tmpDir, "init", "--name", "my-test-app", "--image", "myregistry.azurecr.io/11111111-1111-1111-1111-111111111111/my-test-app");
            Assert.Equal(ExitCodes.Success, code);
            Assert.True(File.Exists(Path.Combine(tmpDir, "awid.toml")));
            var content = File.ReadAllText(Path.Combine(tmpDir, "awid.toml"));
            Assert.Contains("my-test-app", content);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task Init_fails_when_awid_toml_already_exists()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "awid-init-exist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "awid.toml"), "name = \"existing\"");
            var code = await RunDeployAsync(tmpDir, "init");
            Assert.Equal(ExitCodes.Error, code);
            Assert.Contains("already exists", _err.ToString());
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    // ---- awid.toml parsing -------------------------------------------------------------

    [Fact]
    public void AwidToml_parses_all_fields()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "awid-toml-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "awid.toml"), """
                name   = "my-app"
                image  = "myregistry.azurecr.io/11111111-1111-1111-1111-111111111111/my-app"
                port   = 3000
                memory = 512
                cpu    = 0.5
                disk   = 1024
                health_check_path = "/ready"

                [env]
                DATABASE_URL = "postgres://localhost/db"
                SECRET = "abc123"
                """);

            var toml = AwidToml.TryLoad(tmpDir);
            Assert.NotNull(toml);
            Assert.Equal("my-app", toml.Name);
            Assert.Equal("myregistry.azurecr.io/11111111-1111-1111-1111-111111111111/my-app", toml.Image);
            Assert.Equal(3000, toml.Port);
            Assert.Equal(512, toml.MemoryMb);
            Assert.Equal(0.5, toml.CpuCores);
            Assert.Equal(1024, toml.DiskMb);
            Assert.Equal("/ready", toml.HealthCheckPath);
            Assert.Equal("postgres://localhost/db", toml.Env["DATABASE_URL"]);
            Assert.Equal("abc123", toml.Env["SECRET"]);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void AwidToml_returns_null_when_file_missing()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "awid-toml-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            Assert.Null(AwidToml.TryLoad(tmpDir));
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void AwidToml_ignores_comment_lines()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "awid-toml-comment-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "awid.toml"), """
                # top-level comment
                name = "demo" # inline comment
                # image = "not-set"
                """);

            var toml = AwidToml.TryLoad(tmpDir);
            Assert.NotNull(toml);
            Assert.Equal("demo", toml.Name);
            Assert.Null(toml.Image);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void AwidToml_template_round_trips_through_parser()
    {
        // The template produced by Template() must be parseable by TryLoad.
        var tmpDir = Path.Combine(Path.GetTempPath(), "awid-toml-rt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, AwidToml.FileName),
                AwidToml.Template("hello-world", "myregistry.azurecr.io/11111111-1111-1111-1111-111111111111/hello-world"));
            var toml = AwidToml.TryLoad(tmpDir);
            Assert.NotNull(toml);
            Assert.Equal("hello-world", toml.Name);
            Assert.Equal("myregistry.azurecr.io/11111111-1111-1111-1111-111111111111/hello-world", toml.Image);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void AwidToml_escape_round_trips_backslash_n_correctly()
    {
        // "\\n" in a TOML string value must remain as backslash-n, NOT become a newline.
        var tmpDir = Path.Combine(Path.GetTempPath(), "awid-toml-esc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Write a value that literally contains the two characters '\' and 'n'.
            File.WriteAllText(Path.Combine(tmpDir, AwidToml.FileName), """
                name = "my-app"
                image = "reg/app"

                [env]
                WIN_PATH = "C:\\Users\\name"
                NEWLINE_VAL = "line1\\nline2"
                """);

            var toml = AwidToml.TryLoad(tmpDir);
            Assert.NotNull(toml);
            // C:\Users\name — two backslashes in TOML each become one literal backslash
            Assert.Equal(@"C:\Users\name", toml.Env["WIN_PATH"]);
            // "line1\nline2" — \\n in TOML is backslash-n, not a newline
            Assert.Equal("line1\\nline2", toml.Env["NEWLINE_VAL"]);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void AwidToml_parse_error_includes_line_number()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "awid-toml-err-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, AwidToml.FileName), """
                name = "ok"
                port = not-an-integer
                """);
            var ex = Assert.Throws<FormatException>(() => AwidToml.TryLoad(tmpDir));
            // Line number should be mentioned in the message
            Assert.Contains(":2:", ex.Message);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    // ---- logs validation ---------------------------------------------------------------

    [Fact]
    public async Task Logs_without_id_returns_Usage()
    {
        var code = await RunAsync("deploy", "logs");
        Assert.Equal(ExitCodes.Usage, code);
    }

    [Fact]
    public async Task Logs_with_invalid_tail_returns_Usage()
    {
        var code = await RunAsync("deploy", "logs", "some-id", "--tail", "0");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--tail", _err.ToString());
    }

    // ---- push validation ---------------------------------------------------------------

    [Fact]
    public async Task Push_without_awid_toml_returns_error()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "awid-push-no-toml-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var code = await RunDeployAsync(tmpDir, "push");
            Assert.Equal(ExitCodes.Error, code);
            Assert.Contains("awid.toml", _err.ToString());
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    // ---- M8: EMAIL_NOT_VERIFIED error surfacing ------------------------------------------

    [Fact]
    public async Task Create_surfaces_email_not_verified_message_when_server_returns_that_code()
    {
        // Arrange: stand up a fake upstream that returns 403 with EMAIL_NOT_VERIFIED code.
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var fake = builder.Build();

        fake.MapPost("/api/deploy/deployments", () => Results.Json(
            new
            {
                title = "Please verify your email address before deploying.",
                status = 403,
                extensions = new { code = "EMAIL_NOT_VERIFIED" },
            },
            statusCode: 403));

        await fake.StartAsync();
        var address = fake.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.GetRequiredFeature<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()
            .Addresses.First();

        // Build a DeployApiClient pointing at our fake.
        var http = new System.Net.Http.HttpClient { BaseAddress = new Uri(address) };
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "test-token");
        var client = new DeployApiClient(http);

        // Act: call create — should throw DeployException with friendly message.
        var ex = await Assert.ThrowsAsync<DeployException>(() =>
            client.CreateAsync(new CreateDeploymentDto
            {
                Name = "myapp",
                ImageRef = "reg/app@sha256:0000000000000000000000000000000000000000000000000000000000000000",
            }, CancellationToken.None));

        // Assert: the message mentions email verification.
        Assert.Contains("email", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("verif", ex.Message, StringComparison.OrdinalIgnoreCase);

        await fake.StopAsync();
        http.Dispose();
    }
}
