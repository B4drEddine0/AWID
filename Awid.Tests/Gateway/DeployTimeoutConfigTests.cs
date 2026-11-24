using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Awid.Cli.Deploy;
using Awid.Gateway;

namespace Awid.Tests.Gateway;

/// <summary>
/// The Gateway's create and update timeouts are configuration an operator can reach, and they sit below Cloudflare's documented 125-second origin limit with the
/// client timeouts above them: the order Cloudflare &gt; CLI &gt; Gateway is what lets the Gateway's own answer (not a Cloudflare 524 or a CLI timeout) end a slow request.
/// Repository-file checks plus the code defaults; the proxy's behavior with the settings is tested in <see cref="DeployUpdateThroughGatewayTests"/>.
/// </summary>
public sealed class DeployTimeoutConfigTests
{
    private static readonly TimeSpan CloudflareOriginLimit = TimeSpan.FromSeconds(125);   // Cloudflare's documented default Proxy Read Timeout

    private static string Read(string relativePath, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath))).Replace("\r\n", "\n");

    [Fact]
    public void The_defaults_leave_a_wide_margin_below_the_edge_limit_and_still_exceed_the_ordinary_30_seconds()
    {
        var options = new GatewayOptions();

        Assert.Equal(TimeSpan.FromSeconds(90), options.DeployUpdateTimeout);
        Assert.Equal(TimeSpan.FromSeconds(90), options.DeployCreateTimeout);
        Assert.True(options.DeployUpdateTimeout <= TimeSpan.FromSeconds(100) && options.DeployCreateTimeout <= TimeSpan.FromSeconds(100), "at least ~25 s below Cloudflare's 125 s");
        Assert.True(options.DeployUpdateTimeout > TimeSpan.FromSeconds(30) && options.DeployCreateTimeout > TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void The_clients_wait_a_little_longer_than_the_Gateway_but_not_as_long_as_the_edge()
    {
        var gateway = new GatewayOptions();

        Assert.True(PushTiming.Default.UpdateRequestTimeout > gateway.DeployUpdateTimeout && PushTiming.Default.UpdateRequestTimeout < CloudflareOriginLimit);
        Assert.True(DeployCommand.DefaultCreateRequestTimeout > gateway.DeployCreateTimeout && DeployCommand.DefaultCreateRequestTimeout < CloudflareOriginLimit);
        Assert.Null(PushTiming.Default.RequestTimeout);                                   // ordinary requests keep the 30 seconds
    }

    [Theory]
    [InlineData("Gateway__DeployCreateTimeout", "DEPLOY_CREATE_TIMEOUT")]
    [InlineData("Gateway__DeployUpdateTimeout", "DEPLOY_UPDATE_TIMEOUT")]
    public void The_compose_file_passes_the_setting_through_with_the_codes_own_default_and_the_example_documents_it(string setting, string variable)
    {
        var compose = Read("deploy/docker-compose.yml");
        var example = Read("deploy/.env.example");

        var line = Regex.Match(compose, "(?m)^      " + setting + @": \$\{" + variable + @":-([0-9:]+)\}\s*$");
        Assert.True(line.Success, $"deploy/docker-compose.yml does not pass {variable} to {setting}");
        Assert.Equal(TimeSpan.FromSeconds(90), TimeSpan.Parse(line.Groups[1].Value));      // the same as the code's default
        Assert.Matches("(?m)^# " + variable + @"=00:01:30\s", example);                        // optional, commented out, documented
        Assert.DoesNotContain("\n" + variable + "=", example);                                 // an example must not switch anything on
        Assert.Contains("125", example);                                                       // and says why the value must stay low
    }

    [Fact]
    public void The_gateway_image_is_named_by_a_variable_whose_default_is_what_compose_would_have_chosen()
    {
        var lines = Read("deploy/docker-compose.yml").Split('\n');
        var start = Array.FindIndex(lines, l => l == "  gateway:");
        var end = Array.FindIndex(lines, start + 1, l => l.Length > 0 && !l.StartsWith("   ", StringComparison.Ordinal));
        var service = string.Join('\n', lines[start..end]);

        Assert.Contains("    image: ${GATEWAY_IMAGE:-mytunnel-gateway:latest}", service);   // project "mytunnel" + service "gateway" + latest: unchanged for a stack that never sets it
        Assert.Contains("build: { context: .., target: runtime }", service);               // still built from this checkout
        Assert.Matches("(?m)^# GATEWAY_IMAGE=", Read("deploy/.env.example"));
    }
}
