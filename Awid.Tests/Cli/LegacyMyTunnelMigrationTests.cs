using Awid.Cli;
using Awid.Cli.Configuration;

namespace Awid.Tests.Cli;

/// <summary>
/// AWID was called MyTunnel. Settings, the stored token and environment variables from that name keep working.
/// </summary>
public sealed class LegacyMyTunnelMigrationTests : IDisposable
{
    private static readonly Func<string, string?> NoEnvironment = _ => null;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "awid-tests", Guid.NewGuid().ToString("N"));
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    private string AwidDir => Path.Combine(_root, "AWID");

    private string LegacyDir => Path.Combine(_root, "MyTunnel");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private CliSettings Settings() => new(AwidDir, NoEnvironment) { LegacyDirectory = LegacyDir };

    private Task<int> RunAsync(params string[] args) => new CliApp(_out, _err, Settings()).RunAsync(args, CancellationToken.None);

    private void CreateLegacyInstallation(string gateway = "https://old.example.com", string? token = "mt_legacy_token")
    {
        var legacy = new CliSettings(LegacyDir, NoEnvironment);
        legacy.SaveConfig(new CliConfig { Gateway = gateway });
        if (token is not null)
        {
            legacy.Credentials.Save(token);
        }
    }

    private Dictionary<string, byte[]> Snapshot(string directory) =>
        Directory.GetFiles(directory).ToDictionary(file => Path.GetFileName(file), File.ReadAllBytes);

    [Fact]
    public void The_default_location_is_the_awid_folder_and_the_old_folder_is_only_a_migration_source()
    {
        var settings = new CliSettings(environment: NoEnvironment);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        Assert.Equal(Path.Combine(appData, "AWID"), settings.Directory);
        Assert.Equal(Path.Combine(appData, "MyTunnel"), settings.LegacyDirectory);
    }

    [Theory]
    [InlineData("AWID_CONFIG_DIR")]
    [InlineData("MYTUNNEL_CONFIG_DIR")]
    public void An_explicit_config_directory_is_used_as_is_and_nothing_is_migrated(string variable)
    {
        var settings = new CliSettings(environment: name => name == variable ? AwidDir : null);

        Assert.Equal(AwidDir, settings.Directory);
        Assert.Null(settings.LegacyDirectory);
        Assert.Null(settings.MigrateLegacySettings());
    }

    [Fact]
    public void Awid_variables_take_precedence_over_mytunnel_variables()
    {
        var environment = new Dictionary<string, string>
        {
            ["AWID_GATEWAY"] = "https://new.example.com",
            ["MYTUNNEL_GATEWAY"] = "https://old.example.com",
            ["AWID_TOKEN"] = "awid_token",
            ["MYTUNNEL_TOKEN"] = "old_token",
            ["AWID_CONFIG_DIR"] = AwidDir,
            ["MYTUNNEL_CONFIG_DIR"] = LegacyDir,
        };
        var settings = new CliSettings(environment: name => environment.GetValueOrDefault(name));

        Assert.Equal(("https://new.example.com", "AWID_GATEWAY"), settings.ResolveGateway(null));
        Assert.Equal(("awid_token", "AWID_TOKEN"), settings.ResolveToken(null));
        Assert.Equal(AwidDir, settings.Directory);
    }

    [Fact]
    public void Mytunnel_variables_still_work_when_the_awid_ones_are_unset_or_empty()
    {
        var environment = new Dictionary<string, string>
        {
            ["AWID_GATEWAY"] = "",
            ["MYTUNNEL_GATEWAY"] = "https://old.example.com",
            ["MYTUNNEL_TOKEN"] = "old_token",
            ["MYTUNNEL_CONFIG_DIR"] = LegacyDir,
        };
        var settings = new CliSettings(environment: name => environment.GetValueOrDefault(name));

        Assert.Equal(("https://old.example.com", "MYTUNNEL_GATEWAY"), settings.ResolveGateway(null));
        Assert.Equal(("old_token", "MYTUNNEL_TOKEN"), settings.ResolveToken(null));
        Assert.Equal(LegacyDir, settings.Directory);
    }

    [Fact]
    public async Task Settings_and_token_are_copied_once_and_the_old_folder_is_left_unchanged()
    {
        CreateLegacyInstallation();
        var before = Snapshot(LegacyDir);

        Assert.Equal(ExitCodes.Success, await RunAsync("config"));

        Assert.Contains("Copied your MyTunnel settings", _err.ToString());
        var settings = Settings();
        Assert.Equal(("https://old.example.com", settings.ConfigPath), settings.ResolveGateway(null));
        Assert.Equal(("mt_legacy_token", settings.Credentials.Description), settings.ResolveToken(null));
        Assert.Equal(before, Snapshot(LegacyDir));
        Assert.Empty(Directory.GetDirectories(_root, "AWID.migrating-*"));

        _err.GetStringBuilder().Clear();
        Assert.Equal(ExitCodes.Success, await RunAsync("config"));
        Assert.DoesNotContain("Copied", _err.ToString());
    }

    [Fact]
    public async Task An_existing_awid_configuration_is_never_overwritten()
    {
        CreateLegacyInstallation();
        new CliSettings(AwidDir, NoEnvironment).SaveConfig(new CliConfig { Gateway = "https://new.example.com" });

        Assert.Equal(ExitCodes.Success, await RunAsync("config"));

        Assert.DoesNotContain("Copied", _err.ToString());
        var settings = Settings();
        Assert.Equal("https://new.example.com", settings.ResolveGateway(null).Value);
        Assert.Null(settings.ResolveToken(null).Value);
    }

    [Fact]
    public async Task A_token_removed_with_logout_does_not_come_back_from_the_old_folder()
    {
        CreateLegacyInstallation();

        Assert.Equal(ExitCodes.Success, await RunAsync("logout"));
        Assert.Contains("Logged out", _out.ToString());
        Assert.Contains($"A token stored by MyTunnel is still in {Settings().LegacyCredentialPath}", _out.ToString());

        Assert.Equal(ExitCodes.Success, await RunAsync("config"));
        Assert.Null(Settings().ResolveToken(null).Value);
        Assert.NotNull(new CliSettings(LegacyDir, NoEnvironment).Credentials.Load());   // the old folder is untouched
    }

    [Fact]
    public async Task Version_and_help_do_not_migrate()
    {
        CreateLegacyInstallation();

        Assert.Equal(ExitCodes.Success, await RunAsync("--version"));
        Assert.Equal(ExitCodes.Success, await RunAsync("--help"));

        Assert.False(Directory.Exists(AwidDir));
        Assert.StartsWith("awid ", _out.ToString());
    }

    [Fact]
    public void A_legacy_folder_without_settings_creates_nothing()
    {
        Directory.CreateDirectory(LegacyDir);
        File.WriteAllText(Path.Combine(LegacyDir, "unrelated.txt"), "x");

        Assert.Null(Settings().MigrateLegacySettings());
        Assert.False(Directory.Exists(AwidDir));
    }

    [Fact]
    public void Settings_without_a_stored_token_are_migrated_too()
    {
        CreateLegacyInstallation(token: null);

        Assert.NotNull(Settings().MigrateLegacySettings());

        Assert.Equal("https://old.example.com", Settings().ResolveGateway(null).Value);
        Assert.Null(Settings().ResolveToken(null).Value);
    }

    [UnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void The_copied_token_file_is_readable_only_by_its_owner()
    {
        CreateLegacyInstallation();

        Assert.NotNull(Settings().MigrateLegacySettings());

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(AwidDir, "credentials")));
    }
}
