using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Gateway.Tunnels;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Cli;

/// <summary>Runs the real 'awid http' command against a gateway, as a user would.</summary>
public sealed class QuickTunnelCliTests : IDisposable
{
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "awid-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_configDir))
        {
            Directory.Delete(_configDir, recursive: true);
        }
    }

    private static Dictionary<string, string?> AnonymousEnabled(params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string?> { ["Gateway:AnonymousTunnels:Enabled"] = "true" };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return TestTokens.GatewaySettings(settings);
    }

    /// <summary>'awid http' running in the background, like a terminal waiting for Ctrl+C.</summary>
    private sealed class CliRun : IAsyncDisposable
    {
        private readonly CancellationTokenSource _ctrlC = new();

        public CliRun(string configDir, string[] args)
        {
            Task = System.Threading.Tasks.Task.Run(() => new CliApp(Output, Error, new CliSettings(configDir)).RunAsync(args, _ctrlC.Token));
        }

        public SyncWriter Output { get; } = new();

        public SyncWriter Error { get; } = new();

        public Task<int> Task { get; }

        /// <summary>Waits until the CLI prints its public URL (the line after "Forwarding:").</summary>
        public async Task<Uri> PublicUrlAsync()
        {
            for (var i = 0; i < 400; i++)
            {
                var match = Regex.Match(Output.ToString(), @"Forwarding:\r?\n(\S+)\r?\n");
                if (match.Success)
                {
                    return new Uri(match.Groups[1].Value);
                }

                if (Task.IsCompleted)
                {
                    Assert.Fail($"The CLI exited early ({await Task}).\n{Output}\n{Error}");
                }

                await System.Threading.Tasks.Task.Delay(25);
            }

            Assert.Fail($"The CLI never printed a public URL.\n{Output}\n{Error}");
            return null!;
        }

        public async Task<int> CtrlCAsync()
        {
            await _ctrlC.CancelAsync();
            return await Task.WaitAsync(TimeSpan.FromSeconds(15));
        }

        public async ValueTask DisposeAsync()
        {
            await _ctrlC.CancelAsync();
            try
            {
                await Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
        }
    }

    private CliRun Http(GatewayHost gateway, params string[] args) =>
        new(_configDir, ["http", .. args, "--gateway", gateway.BaseUri.GetLeftPart(UriPartial.Authority)]);

    private async Task LoginWithTokenAsync(string token)
    {
        var app = new CliApp(new StringWriter(), new StringWriter(), new CliSettings(_configDir));
        Assert.Equal(ExitCodes.Success, await app.RunAsync(["login", "--token", token], CancellationToken.None));
    }

    private static async Task<HttpResponseMessage> GetThroughAsync(GatewayHost gateway, Uri publicUrl, string path)
    {
        using var http = new HttpClient { BaseAddress = gateway.BaseUri, Timeout = TimeSpan.FromSeconds(30) };
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = publicUrl.Host;
        return await http.SendAsync(request);
    }

    [Fact]
    public async Task Without_login_http_prints_a_temporary_url_that_reaches_the_local_app_until_ctrl_c()
    {
        await using var gateway = await GatewayHost.StartAsync(AnonymousEnabled());
        await using var local = await LocalApp.StartAsync();
        await using var cli = Http(gateway, local.Origin.Port.ToString());

        var url = await cli.PublicUrlAsync();
        var output = cli.Output.ToString();
        Assert.Contains("Requesting temporary tunnel...", output);
        Assert.Contains("Tunnel status: online (temporary)", output);
        Assert.Contains($"    -> http://localhost:{local.Origin.Port}", output);
        Assert.DoesNotContain("login", output.Split("Forwarding:")[0], StringComparison.OrdinalIgnoreCase); // no login prompt
        Assert.Matches(@"^[a-z0-9]{12}\.localhost$", url.Host);

        using (var response = await GetThroughAsync(gateway, url, "/"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Hello from my local application!", await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(ExitCodes.Success, await cli.CtrlCAsync());
        Assert.Contains("Tunnel stopped.", cli.Output.ToString());
        Assert.Equal(0, gateway.Services.GetRequiredService<TunnelRegistry>().Count);
        using var after = await GetThroughAsync(gateway, url, "/");
        Assert.Equal(HttpStatusCode.NotFound, after.StatusCode);
    }

    [Fact]
    public async Task An_old_stored_token_that_the_gateway_rejects_falls_back_to_a_temporary_tunnel()
    {
        await using var gateway = await GatewayHost.StartAsync(AnonymousEnabled());
        await LoginWithTokenAsync("mt_revoked_or_expired_token");
        await using var cli = Http(gateway, "1");

        var url = await cli.PublicUrlAsync();
        var output = cli.Output.ToString();
        Assert.Contains("Requesting tunnel for your account...", output);
        Assert.Contains("stored access token was not accepted", output);
        Assert.Contains("Tunnel status: online (temporary)", output);
        Assert.DoesNotContain("mt_revoked_or_expired_token", output + cli.Error);
        Assert.True(gateway.Services.GetRequiredService<TunnelRegistry>().TryGet(url.Host.Split('.')[0], out var session));
        Assert.True(session.Principal.IsAnonymous);
    }

    [Fact]
    public async Task A_valid_stored_login_keeps_using_the_account_and_anonymous_opts_out()
    {
        await using var gateway = await GatewayHost.StartAsync(AnonymousEnabled());
        await LoginWithTokenAsync(TestTokens.TokenA);
        var registry = gateway.Services.GetRequiredService<TunnelRegistry>();

        await using (var cli = Http(gateway, "1"))
        {
            var url = await cli.PublicUrlAsync();
            Assert.Contains("Tunnel status: online", cli.Output.ToString());
            Assert.DoesNotContain("temporary", cli.Output.ToString());
            Assert.True(registry.TryGet(url.Host.Split('.')[0], out var session));
            Assert.Equal(TestTokens.UserA, session.UserId);
        }

        await using var anonymous = Http(gateway, "1", "--anonymous");
        var anonymousUrl = await anonymous.PublicUrlAsync();
        Assert.Contains("Tunnel status: online (temporary)", anonymous.Output.ToString());
        Assert.True(registry.TryGet(anonymousUrl.Host.Split('.')[0], out var anonymousSession));
        Assert.True(anonymousSession.Principal.IsAnonymous);
    }

    [Fact]
    public async Task Explicit_token_and_subdomain_create_an_authenticated_tunnel()
    {
        await using var gateway = await GatewayHost.StartAsync(AnonymousEnabled());
        await using var cli = Http(gateway, "1", "--token", TestTokens.TokenA, "--subdomain", "demo");

        var url = await cli.PublicUrlAsync();
        Assert.Equal("http://demo.localhost/", url.AbsoluteUri);
        Assert.Contains("Requesting tunnel for your account...", cli.Output.ToString());
        Assert.Equal(ExitCodes.Success, await cli.CtrlCAsync());
    }

    [Fact]
    public async Task An_explicit_token_that_is_rejected_never_falls_back_to_anonymous()
    {
        await using var gateway = await GatewayHost.StartAsync(AnonymousEnabled());
        await using var cli = Http(gateway, "1", "--token", "mt_wrong_token");

        Assert.Equal(ExitCodes.Rejected, await cli.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Contains("unauthorized", cli.Error.ToString());
        Assert.Equal(0, gateway.Services.GetRequiredService<TunnelRegistry>().Count);
    }

    [Fact]
    public async Task Choosing_a_subdomain_without_login_explains_that_an_account_is_needed()
    {
        await using var gateway = await GatewayHost.StartAsync(AnonymousEnabled());
        await using var cli = Http(gateway, "1", "--subdomain", "demo");

        Assert.Equal(ExitCodes.Rejected, await cli.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Contains("awid login", cli.Error.ToString());
    }

    [Theory]
    [InlineData("--subdomain", "demo")]
    [InlineData("--token", "x")]
    public async Task Anonymous_cannot_be_combined_with_account_options(string option, string value)
    {
        var app = new CliApp(new StringWriter(), new StringWriter(), new CliSettings(_configDir));
        Assert.Equal(ExitCodes.Usage, await app.RunAsync(["http", "5019", "--anonymous", option, value], CancellationToken.None));
    }

    [Fact]
    public async Task A_gateway_without_anonymous_tunnels_tells_the_user_to_log_in()
    {
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings());
        await using var cli = Http(gateway, "1");

        Assert.Equal(ExitCodes.Rejected, await cli.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Contains("requires an account", cli.Error.ToString());
    }

    [Fact]
    public async Task An_expired_temporary_tunnel_stops_the_cli_with_an_explanation()
    {
        await using var gateway = await GatewayHost.StartAsync(AnonymousEnabled(("Gateway:AnonymousTunnels:MaxDuration", "00:00:02")));
        await using var cli = Http(gateway, "1");
        await cli.PublicUrlAsync();

        Assert.Equal(ExitCodes.Rejected, await cli.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains("maximum duration", cli.Error.ToString());
        Assert.Single(Regex.Matches(cli.Output.ToString(), "Forwarding:")); // did not silently start a new tunnel
    }

    /// <summary>The CLI writes from several threads; StringWriter alone is not thread-safe.</summary>
    private sealed class SyncWriter : StringWriter
    {
        private readonly object _gate = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_gate)
            {
                base.Write(value);
            }
        }

        public override void Write(string? value)
        {
            lock (_gate)
            {
                base.Write(value);
            }
        }

        public override void Write(char[] buffer, int index, int count)
        {
            lock (_gate)
            {
                base.Write(buffer, index, count);
            }
        }

        public override void WriteLine(string? value)
        {
            lock (_gate)
            {
                base.Write(value);
                base.Write(CoreNewLine);
            }
        }

        public override string ToString()
        {
            lock (_gate)
            {
                return base.ToString();
            }
        }
    }
}
