using Awid.Runtime;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>
/// D2: the registry login is a root-owned file handed over by systemd (LoadCredential=); it is read when needed, never logged, never part of an exception
/// message, and a configured file that cannot be used makes the pull fail closed.
/// </summary>
public sealed class RegistryCredentialTests : IDisposable
{
    private const string Secret = "S3cr3t-Value-That-Must-Never-Appear-Anywhere";
    private readonly string _dir = Directory.CreateTempSubdirectory("awid-cred-").FullName;

    private string Write(string content, string name = "acr-credential")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static FileRegistryCredentialSource Source(string? file, CapturingLogger<FileRegistryCredentialSource>? logger = null, string? name = null) =>
        new(Options.Create(new RuntimeOptions { RegistryCredentialFile = file, RegistryCredentialName = name ?? "acr-credential" }), logger ?? new CapturingLogger<FileRegistryCredentialSource>());

    [Theory]
    [InlineData("robot\n" + Secret + "\n")]
    [InlineData("robot\n" + Secret)]
    [InlineData("robot\r\n" + Secret + "\r\n")]
    public async Task A_two_line_file_gives_the_user_and_the_secret(string content)
    {
        var auth = await Source(Write(content)).GetAsync("registry.example.com", default);

        Assert.Equal(("robot", Secret, "registry.example.com"), (auth!.Username, auth.Password, auth.ServerAddress));
    }

    [Theory]
    [InlineData("")]
    [InlineData("robot\n")]
    [InlineData("robot\n\n")]
    [InlineData("\n" + Secret + "\n")]
    [InlineData("robot\n" + Secret + "\nextra-line\n")]
    [InlineData("robot\n" + Secret + "\n\n")]
    [InlineData("rob\u0007ot\n" + Secret + "\n")]
    public async Task A_malformed_file_is_an_error_and_the_message_never_contains_the_secret(string content)
    {
        var path = Write(content);

        var ex = await Assert.ThrowsAsync<RegistryCredentialException>(() => Source(path).GetAsync("registry.example.com", default));

        Assert.DoesNotContain(Secret, ex.Message);
        Assert.DoesNotContain(Secret, ex.ToString());
        Assert.Contains("two non-empty lines", ex.Message);
    }

    [Fact]
    public async Task An_unreadable_configured_file_is_an_error_not_an_anonymous_pull()
    {
        var ex = await Assert.ThrowsAsync<RegistryCredentialException>(() => Source(Path.Combine(_dir, "does-not-exist")).GetAsync("registry.example.com", default));
        Assert.Contains("cannot be read", ex.Message);
    }

    [Fact]
    public async Task Nothing_configured_means_anonymous_and_says_so_once()
    {
        var logger = new CapturingLogger<FileRegistryCredentialSource>();
        var saved = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
        try
        {
            Environment.SetEnvironmentVariable("CREDENTIALS_DIRECTORY", null);
            var source = Source(null, logger);

            Assert.Null(await source.GetAsync("registry.example.com", default));
            Assert.Null(await source.GetAsync("registry.example.com", default));

            Assert.Equal(1, logger.Count(Microsoft.Extensions.Logging.LogLevel.Warning));
        }
        finally { Environment.SetEnvironmentVariable("CREDENTIALS_DIRECTORY", saved); }
    }

    [Fact]
    public async Task The_systemd_credentials_directory_is_used_with_the_configured_name()
    {
        Write("robot\n" + Secret + "\n", "acr-credential");
        var saved = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
        try
        {
            Environment.SetEnvironmentVariable("CREDENTIALS_DIRECTORY", _dir);

            var auth = await Source(null).GetAsync("registry.example.com", default);

            Assert.Equal("robot", auth!.Username);
            Assert.Null(await Source(null, name: "another-name").GetAsync("registry.example.com", default));   // another credential name is not that file
        }
        finally { Environment.SetEnvironmentVariable("CREDENTIALS_DIRECTORY", saved); }
    }

    [Fact]
    public async Task A_rotated_credential_is_picked_up_without_a_restart()
    {
        var path = Write("robot\nold-secret\n");
        var source = Source(path);
        Assert.Equal("old-secret", (await source.GetAsync("registry.example.com", default))!.Password);

        File.WriteAllText(path, "robot\nnew-secret\n");

        Assert.Equal("new-secret", (await source.GetAsync("registry.example.com", default))!.Password);
    }

    [Fact]
    public async Task The_secret_is_never_written_to_a_log()
    {
        var logger = new CapturingLogger<FileRegistryCredentialSource>();
        await Source(Write("robot\n" + Secret + "\n"), logger).GetAsync("registry.example.com", default);
        await Assert.ThrowsAsync<RegistryCredentialException>(() => Source(Write("onlyone\n", "bad"), logger).GetAsync("registry.example.com", default));

        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(Secret));
    }

    [Fact]
    public void The_source_never_logs_or_formats_the_password()
    {
        var code = RepoSource.Code("Awid.Runtime/RegistryCredentials.cs");
        Assert.DoesNotMatch(@"(?i)log\w*\([^;]*\bPassword\b", code);
        Assert.DoesNotMatch(@"\$""[^""]*\{[^}]*(lines\[1\]|Password)", code);
    }

    [Fact]
    public async Task A_pull_with_an_unusable_credential_never_reaches_the_registry()
    {
        var rig = new Rig();
        var bad = new FileRegistryCredentialSource(Options.Create(new RuntimeOptions { RegistryCredentialFile = Write("one-line\n", "bad2") }), new CapturingLogger<FileRegistryCredentialSource>());
        var containers = new ContainerManager(rig.Docker.Client, rig.Networks, rig.Gate, bad, rig.Images, Options.Create(rig.Options), Microsoft.Extensions.Logging.Abstractions.NullLogger<ContainerManager>.Instance);

        await Assert.ThrowsAsync<RegistryCredentialException>(() => containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Empty(rig.Docker.PullAuths);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }
}
