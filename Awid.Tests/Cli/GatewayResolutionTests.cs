using Awid.Cli;
using Awid.Cli.Configuration;

namespace Awid.Tests.Cli;

/// <summary>
/// Which gateway the CLI uses: --gateway, then AWID_GATEWAY (or MYTUNNEL_GATEWAY), then config.json, then
/// the production gateway. The environment is injected, so a variable set on the test machine has no effect.
/// </summary>
public sealed class GatewayResolutionTests : IDisposable
{
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "awid-tests", Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string> _environment = [];
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    private CliSettings Settings() => new(_configDir, name => _environment.GetValueOrDefault(name));

    private Task<int> RunAsync(params string[] args) =>
        new CliApp(_out, _err, Settings(), openBrowser: _ => false).RunAsync(args, CancellationToken.None);

    public void Dispose()
    {
        if (Directory.Exists(_configDir))
        {
            Directory.Delete(_configDir, recursive: true);
        }
    }

    [Fact]
    public void Default_is_the_production_gateway()
    {
        Assert.Equal("https://awid.dev", CliSettings.DefaultGateway);
        Assert.Equal(("https://awid.dev", "default"), Settings().ResolveGateway(null));
    }

    [Fact]
    public async Task Config_command_shows_the_production_default()
    {
        Assert.Equal(ExitCodes.Success, await RunAsync("config"));
        Assert.Contains("https://awid.dev  (default)", _out.ToString());
    }

    [Fact]
    public void Each_source_overrides_the_ones_below_it()
    {
        var settings = Settings();
        settings.SaveConfig(new CliConfig { Gateway = "https://config.example.com" });
        Assert.Equal(("https://config.example.com", settings.ConfigPath), settings.ResolveGateway(null));

        _environment["MYTUNNEL_GATEWAY"] = "https://legacy-env.example.com";
        Assert.Equal(("https://legacy-env.example.com", "MYTUNNEL_GATEWAY"), settings.ResolveGateway(null));

        _environment["AWID_GATEWAY"] = "https://env.example.com";
        Assert.Equal(("https://env.example.com", "AWID_GATEWAY"), settings.ResolveGateway(null));

        Assert.Equal(("https://option.example.com", "--gateway option"), settings.ResolveGateway("https://option.example.com"));
    }

    [Fact]
    public void Empty_values_fall_through_to_the_default()
    {
        _environment["AWID_GATEWAY"] = "";
        Settings().SaveConfig(new CliConfig { Gateway = "" });
        Assert.Equal(("https://awid.dev", "default"), Settings().ResolveGateway("  "));
    }

    [Fact]
    public async Task Localhost_stays_available_through_an_explicit_override()
    {
        _environment["AWID_GATEWAY"] = "http://localhost:5018";
        Assert.Equal(("http://localhost:5018", "AWID_GATEWAY"), Settings().ResolveGateway(null));

        _environment.Clear();
        Assert.Equal(ExitCodes.Success, await RunAsync("config", "set", "gateway", "http://localhost:5018"));
        Assert.Equal("http://localhost:5018", Settings().ResolveGateway(null).Value);

        Assert.Equal(("http://127.0.0.1:5018", "--gateway option"), Settings().ResolveGateway("http://127.0.0.1:5018"));
    }

    // The values contain a space, so no command gets as far as the network; each reports the URL it resolved.
    public static TheoryData<string, string> Sources => new()
    {
        { "config", "bad config-gateway" },
        { "AWID_GATEWAY", "bad env-gateway" },
        { "--gateway", "bad option-gateway" },
    };

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Login_status_and_http_use_the_same_resolved_gateway(string source, string expected)
    {
        Settings().SaveConfig(new CliConfig { Gateway = "bad config-gateway" });
        if (source != "config")
        {
            _environment["AWID_GATEWAY"] = "bad env-gateway";
        }

        string[] option = source == "--gateway" ? ["--gateway", "bad option-gateway"] : [];

        Assert.Equal(ExitCodes.Usage, await RunAsync(["login", .. option]));
        Assert.Contains($"Invalid gateway URL '{expected}'.", _err.ToString());

        _err.GetStringBuilder().Clear();
        Assert.Equal(ExitCodes.Usage, await RunAsync(["http", "5019", .. option]));
        Assert.Contains($"Invalid gateway URL '{expected}'.", _err.ToString());

        Assert.Equal(ExitCodes.Usage, await RunAsync(["status", .. option]));
        Assert.Contains($"Gateway:      {expected}  (", _out.ToString());
    }
}
