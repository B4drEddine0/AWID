using Awid.Cli.Deploy.Init;

namespace Awid.Tests.Cli.Init;

public sealed class DockerIgnoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("awid-dockerignore-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private void Touch(string relative, string content = "x")
    {
        var path = Path.Combine(_dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    // ---- the pattern rules (BuildKit semantics) ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("node_modules", "node_modules", true)]
    [InlineData("node_modules", "node_modules/react/index.js", true)]            // a matched directory excludes everything below it
    [InlineData("node_modules", "src/node_modules/x.js", false)]                 // patterns are anchored at the context root...
    [InlineData("**/node_modules", "src/node_modules/x.js", true)]               // ...unless they say otherwise
    [InlineData("*.log", "debug.log", true)]
    [InlineData("*.log", "logs/debug.log", false)]                               // '*' does not cross a '/'
    [InlineData("**/*.log", "logs/deep/debug.log", true)]
    [InlineData(".env*", ".env", true)]
    [InlineData(".env*", ".env.local", true)]
    [InlineData(".env*", "config/.env", false)]
    [InlineData("/secret.txt", "secret.txt", true)]                              // a leading '/' is the same as none
    [InlineData("./secret.txt", "secret.txt", true)]
    [InlineData("build/", "build/out.js", true)]                                 // a trailing '/' names a directory
    [InlineData("a?c", "abc", true)]
    [InlineData("a?c", "a/c", false)]
    [InlineData("[ab]x", "ax", true)]
    [InlineData("[!ab]x", "cx", true)]
    [InlineData("[!ab]x", "ax", false)]
    public void A_single_pattern_matches_as_Docker_does(string pattern, string path, bool ignored)
    {
        Assert.Equal(ignored, DockerIgnore.Parse(pattern).IsIgnored(path));
    }

    [Fact]
    public void The_last_matching_pattern_wins_and_an_exclamation_mark_re_includes()
    {
        var ignore = DockerIgnore.Parse("*.md\n!README.md\n");

        Assert.True(ignore.IsIgnored("CHANGELOG.md"));
        Assert.False(ignore.IsIgnored("README.md"));

        var reversed = DockerIgnore.Parse("!README.md\n*.md\n");
        Assert.True(reversed.IsIgnored("README.md"));          // order matters
    }

    [Fact]
    public void Comments_blank_lines_and_windows_line_endings_are_handled()
    {
        var ignore = DockerIgnore.Parse("# comment\r\n\r\n  node_modules  \r\n.git\r\n");

        Assert.True(ignore.IsIgnored("node_modules/a"));
        Assert.True(ignore.IsIgnored(".git/config"));
        Assert.False(ignore.IsIgnored("src/app.js"));
    }

    [Fact]
    public void An_empty_or_missing_file_ignores_nothing()
    {
        Assert.False(DockerIgnore.Empty.IsIgnored(".env"));
        Assert.False(DockerIgnore.Parse(null).IsIgnored(".env"));
        Assert.False(DockerIgnore.Parse("").IsIgnored("anything"));
    }

    // ---- the secrets that would be sent to the build -------------------------------------------------------------------------------------

    [Fact]
    public void Credential_looking_files_that_are_not_ignored_are_reported()
    {
        Touch(".env");
        Touch(".env.production");
        Touch("config/service-account-prod.json");
        Touch("keys/server.pem");
        Touch("id_rsa");
        Touch("src/app.js");
        Touch("README.md");

        var found = DockerIgnore.Empty.SecretFilesInContext(_dir);

        Assert.Contains(".env", found);
        Assert.Contains(".env.production", found);
        Assert.Contains("config/service-account-prod.json", found);
        Assert.Contains("keys/server.pem", found);
        Assert.Contains("id_rsa", found);
        Assert.DoesNotContain("src/app.js", found);
        Assert.DoesNotContain("README.md", found);
    }

    [Fact]
    public void Ignored_files_and_the_committed_env_templates_are_not_reported()
    {
        Touch(".env");
        Touch(".env.example");
        Touch(".env.sample");
        Touch("keys/server.pem");

        var found = DockerIgnore.Parse(".env*\n!.env.example\nkeys\n").SecretFilesInContext(_dir);

        Assert.Empty(found);
        Assert.Contains(".env", DockerIgnore.Empty.SecretFilesInContext(_dir));
        Assert.DoesNotContain(".env.example", DockerIgnore.Empty.SecretFilesInContext(_dir));
        Assert.DoesNotContain(".env.sample", DockerIgnore.Empty.SecretFilesInContext(_dir));
    }

    [Fact]
    public void The_walk_never_enters_dependency_folders_or_ignored_directories()
    {
        Touch("node_modules/pkg/.env");
        Touch(".git/credentials");
        Touch("vendor/key.pem");
        Touch("secretsdir/.env");

        var found = DockerIgnore.Parse("secretsdir\n").SecretFilesInContext(_dir);

        Assert.Empty(found);
    }

    [Fact]
    public void The_report_is_bounded()
    {
        for (var i = 0; i < 40; i++) Touch($"d{i}/.env");

        Assert.Equal(5, DockerIgnore.Empty.SecretFilesInContext(_dir, limit: 5).Count);
    }

    [Fact]
    public void A_dockerfile_specific_ignore_file_wins_over_the_general_one()
    {
        Touch(".dockerignore", "general\n");
        Touch("Dockerfile.prod.dockerignore", "specific\n");

        Assert.EndsWith("Dockerfile.prod.dockerignore", DockerIgnore.FindFor(_dir, "Dockerfile.prod"));
        Assert.EndsWith(".dockerignore", DockerIgnore.FindFor(_dir, "Dockerfile"));
        Assert.True(DockerIgnore.Load(_dir, "Dockerfile.prod").IsIgnored("specific"));
        Assert.False(DockerIgnore.Load(_dir, "Dockerfile.prod").IsIgnored("general"));
        Assert.Null(DockerIgnore.FindFor(Directory.CreateTempSubdirectory("awid-empty-").FullName, "Dockerfile"));
    }
}
