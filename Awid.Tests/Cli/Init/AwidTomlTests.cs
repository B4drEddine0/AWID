using Awid.Cli.Deploy;

namespace Awid.Tests.Cli.Init;

/// <summary>
/// The awid.toml parser and writer after the init work: the new optional keys, the sections, and the guarantee that every configuration that worked before still means the same.
/// </summary>
public sealed class AwidTomlTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("awid-toml-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private AwidToml Load(string text)
    {
        File.WriteAllText(Path.Combine(_dir, "awid.toml"), text);
        return AwidToml.TryLoad(_dir)!;
    }

    // ---- compatibility: what worked before keeps working -------------------------------------------------------------------------------------

    [Fact]
    public void The_original_template_still_parses_to_the_same_defaults()
    {
        var toml = Load(AwidToml.Template("hello-world", "reg.example.com/11111111-1111-1111-1111-111111111111/hello-world"));

        Assert.Equal("hello-world", toml.Name);
        Assert.Equal(8080, toml.Port);
        Assert.Equal(256, toml.MemoryMb);
        Assert.False(toml.HasEnvSection);
        Assert.Null(toml.Dockerfile);
        Assert.Empty(toml.BuildArgs);
        Assert.Empty(toml.BuildSecrets);
    }

    [Fact]
    public void An_env_section_is_still_supported_and_still_makes_the_file_state_the_complete_set()
    {
        var toml = Load("name = \"app\"\nimage = \"r/x/app\"\n\n[env]\nA = \"1\"\nB = \"two words\"\n");

        Assert.True(toml.HasEnvSection);
        Assert.Equal("1", toml.Env["A"]);
        Assert.Equal("two words", toml.Env["B"]);
    }

    [Fact]
    public void An_empty_env_section_still_counts_as_a_section()
    {
        Assert.True(Load("name = \"app\"\n[env]\n").HasEnvSection);
    }

    [Fact]
    public void Unknown_top_level_keys_are_still_ignored_for_forward_compatibility()
    {
        var toml = Load("name = \"app\"\nfuture_key = \"x\"\nport = 3000\n");

        Assert.Equal(3000, toml.Port);
    }

    // ---- the section fix ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Keys_of_an_unknown_section_are_not_read_as_top_level_keys()
    {
        // Before the fix, the port below silently became the deployment's port.
        var toml = Load("name = \"app\"\nimage = \"r/x/app\"\n\n[something]\nport = 1234\nname = \"other\"\n");

        Assert.Equal(8080, toml.Port);
        Assert.Equal("app", toml.Name);
    }

    [Fact]
    public void Sections_do_not_leak_into_each_other()
    {
        var toml = Load("name = \"app\"\n[build.args]\nNEXT_PUBLIC_X = \"1\"\n[env]\nA = \"b\"\n[other]\nC = \"d\"\n");

        Assert.Equal(["NEXT_PUBLIC_X"], toml.BuildArgs.Keys);
        Assert.Equal(["A"], toml.Env.Keys);
    }

    // ---- the new keys ------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Dockerfile_build_args_and_build_secret_names_are_read()
    {
        var toml = Load("""
            name = "app"
            image = "r/x/app"
            dockerfile = "docker/Dockerfile.prod"
            build_secrets = ["NPM_TOKEN", "GH_TOKEN"]

            [build.args]
            NEXT_PUBLIC_API_URL = "https://api.example.com"
            NODE_ENV = "production"
            """);

        Assert.Equal("docker/Dockerfile.prod", toml.Dockerfile);
        Assert.Equal(["NPM_TOKEN", "GH_TOKEN"], toml.BuildSecrets);
        Assert.Equal("https://api.example.com", toml.BuildArgs["NEXT_PUBLIC_API_URL"]);
        Assert.Equal("production", toml.BuildArgs["NODE_ENV"]);
    }

    [Theory]
    [InlineData("build_secrets = []", 0)]
    [InlineData("build_secrets = [ ]", 0)]
    [InlineData("build_secrets = [\"A\"]", 1)]
    [InlineData("build_secrets = [\"A\",\"B\" , \"C\"]", 3)]
    [InlineData("build_secrets = [\"A,B\"]", 1)]                  // a comma inside a string is not a separator
    [InlineData("build_secrets = [\"A\"]   # why", 1)]
    public void Build_secret_arrays_parse(string line, int count)
    {
        Assert.Equal(count, Load("name = \"app\"\n" + line + "\n").BuildSecrets.Count);
    }

    [Theory]
    [InlineData("build_secrets = \"A\"")]
    [InlineData("build_secrets = [A]")]
    [InlineData("build_secrets = [\"A\"")]
    [InlineData("build_secrets = [\"A]")]
    public void A_malformed_array_is_an_error_naming_the_line(string line)
    {
        File.WriteAllText(Path.Combine(_dir, "awid.toml"), "name = \"app\"\n" + line + "\n");

        var ex = Assert.Throws<FormatException>(() => AwidToml.TryLoad(_dir));

        Assert.Contains(":2:", ex.Message);
    }

    // ---- the generated template --------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_generated_template_round_trips_and_writes_no_env_section()
    {
        var text = AwidToml.Template(new AwidToml.GeneratedSettings(
            "my-shop", "reg.example.com/11111111-1111-1111-1111-111111111111/my-shop", Port: 8080, MemoryMb: 384, CpuCores: 0.5,
            HealthCheckPath: "/api/health", BuildArgs: new Dictionary<string, string> { ["NEXT_PUBLIC_API_URL"] = "https://api.example.com" }, DetectedAs: "Next.js (npm)"));

        var toml = Load(text);

        Assert.Equal(("my-shop", 8080, 384, 0.5, "/api/health"), (toml.Name, toml.Port, toml.MemoryMb, toml.CpuCores, toml.HealthCheckPath));
        Assert.Equal("https://api.example.com", toml.BuildArgs["NEXT_PUBLIC_API_URL"]);
        Assert.False(toml.HasEnvSection);
        Assert.Contains("# Detected: Next.js (npm)", text);
        Assert.Contains("awid deploy env", text);                    // where variables live instead
        Assert.DoesNotContain("\n[env]", text);
    }

    [Fact]
    public void Without_a_health_path_the_template_leaves_it_commented_so_the_default_applies()
    {
        var toml = Load(AwidToml.Template(new AwidToml.GeneratedSettings("shop", "r/x/shop")));

        Assert.Equal("/health", toml.HealthCheckPath);               // the parser's default: nothing was set
        Assert.Contains("# health_check_path", AwidToml.Template(new AwidToml.GeneratedSettings("shop", "r/x/shop")));
    }

    [Fact]
    public void Values_with_quotes_and_backslashes_survive_a_round_trip()
    {
        var text = AwidToml.Template(new AwidToml.GeneratedSettings("shop", "r/x/shop", BuildArgs: new Dictionary<string, string> { ["A"] = "he said \"hi\" \\ there" }));

        Assert.Equal("he said \"hi\" \\ there", Load(text).BuildArgs["A"]);
    }

    [Fact]
    public void Save_writes_the_new_keys_back_so_a_loaded_file_survives_a_save()
    {
        var toml = Load("name = \"app\"\nimage = \"r/x/app\"\ndockerfile = \"Dockerfile.prod\"\nbuild_secrets = [\"A\"]\n[build.args]\nX = \"1\"\n");
        var other = Directory.CreateTempSubdirectory("awid-toml-save-").FullName;

        toml.Save(other);
        var again = AwidToml.TryLoad(other)!;

        Assert.Equal(("Dockerfile.prod", "1"), (again.Dockerfile, again.BuildArgs["X"]));
        Assert.Equal(["A"], again.BuildSecrets);
    }
}
