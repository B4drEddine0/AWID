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
        private readonly TunnelTimeline _timeline;

        public CliRun(string configDir, string[] args, TunnelTimeline timeline, string label)
        {
            _timeline = timeline;
            var first = true;
            Output = new SyncWriter(line =>
            {
                var milestone = first || line.StartsWith("Requesting", StringComparison.Ordinal)
                    || line.StartsWith("Tunnel status", StringComparison.Ordinal) || line == "Forwarding:";
                first = false;
                timeline.Add(label, $"stdout: {line}", milestone);
            });
            Error = new SyncWriter(line => timeline.Add(label, $"stderr: {line}", milestone: true));

            // Arguments can carry tokens, so only the command is recorded.
            timeline.Add(label, $"CLI started: awid {args[0]} ({args.Length - 1} more arguments)", milestone: true);
            Task = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    var exitCode = await new CliApp(Output, Error, new CliSettings(configDir)).RunAsync(args, _ctrlC.Token);
                    timeline.Add(label, $"CLI exited with code {exitCode}", milestone: true);
                    return exitCode;
                }
                catch (Exception ex)
                {
                    timeline.Add(label, $"CLI threw {ex.GetType().Name}", milestone: true);
                    throw;
                }
            });
        }

        public SyncWriter Output { get; }

        public SyncWriter Error { get; }

        public Task<int> Task { get; }

        /// <summary>Everything a failure needs: the CLI's own output, then what the CLI and the gateway did and when.</summary>
        public string Details() => $"{Output}\n{Error}\n{_timeline.Render()}";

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
                    Assert.Fail($"The CLI exited early ({await Task}).\n{Details()}");
                }

                await System.Threading.Tasks.Task.Delay(25);
            }

            Assert.Fail($"The CLI never printed a public URL.\n{Details()}");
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

    private int _cliRuns;

    /// <summary>Starts a gateway that records what it sees, so a failure can show whether the time went to the CLI or the gateway.</summary>
    private static Task<GatewayHost> StartGatewayAsync(IDictionary<string, string?> settings) =>
        GatewayHost.StartAsync(settings, timeline: new TunnelTimeline());

    private CliRun Http(GatewayHost gateway, params string[] args) =>
        new(_configDir, ["http", .. args, "--gateway", gateway.BaseUri.GetLeftPart(UriPartial.Authority)],
            gateway.Timeline ?? throw new InvalidOperationException("Start the gateway with StartGatewayAsync."),
            $"cli#{Interlocked.Increment(ref _cliRuns)}");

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
        await using var gateway = await StartGatewayAsync(AnonymousEnabled());
        await using var local = await LocalApp.StartAsync();
        await using var cli = Http(gateway, local.Origin.Port.ToString());

        var url = await cli.PublicUrlAsync();
        var output = cli.Output.ToString();
        Assert.Contains("Requesting temporary tunnel...", output);
        Assert.Contains("Tunnel status: online (temporary)", output);
        Assert.Contains($"    -> http://localhost:{local.Origin.Port}", output);
        Assert.DoesNotContain("login", output.Split("Forwarding:")[0], StringComparison.OrdinalIgnoreCase); // no login prompt
        Assert.NotNull(gateway.Timeline!.FirstMilestone("stdout: Requesting temporary tunnel..."));
        Assert.NotNull(gateway.Timeline.FirstMilestone("stdout: Forwarding:"));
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
        await using var gateway = await StartGatewayAsync(AnonymousEnabled());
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
        await using var gateway = await StartGatewayAsync(AnonymousEnabled());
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
        await using var gateway = await StartGatewayAsync(AnonymousEnabled());
        await using var cli = Http(gateway, "1", "--token", TestTokens.TokenA, "--subdomain", "demo");

        var url = await cli.PublicUrlAsync();
        Assert.Equal("http://demo.localhost/", url.AbsoluteUri);
        Assert.Contains("Requesting tunnel for your account...", cli.Output.ToString());
        Assert.Equal(ExitCodes.Success, await cli.CtrlCAsync());
    }

    [Fact]
    public async Task An_explicit_token_that_is_rejected_never_falls_back_to_anonymous()
    {
        await using var gateway = await StartGatewayAsync(AnonymousEnabled());
        await using var cli = Http(gateway, "1", "--token", "mt_wrong_token");

        Assert.Equal(ExitCodes.Rejected, await cli.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Contains("unauthorized", cli.Error.ToString());
        Assert.Equal(0, gateway.Services.GetRequiredService<TunnelRegistry>().Count);
    }

    [Fact]
    public async Task A_failed_wait_for_the_public_url_reports_the_cli_and_gateway_timeline()
    {
        await using var gateway = await StartGatewayAsync(TestTokens.GatewaySettings()); // no anonymous tunnels: the CLI is rejected and exits
        await using var cli = Http(gateway, "1", "--token", "mt_wrong_token");

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => cli.PublicUrlAsync());

        Assert.Contains("The CLI exited early", failure.Message);
        Assert.Contains("--- Diagnostics: tunnel timeline", failure.Message);
        Assert.Contains("cli#1", failure.Message);
        Assert.Contains("CLI started: awid http", failure.Message);
        Assert.Contains("conn 1: WebSocket connection accepted", failure.Message);
        Assert.Contains("conn 1: first bytes received from the client", failure.Message);
        Assert.Contains("registration not completed: unauthorized", failure.Message);
        Assert.Contains($"CLI exited with code {ExitCodes.Rejected}", failure.Message);
        Assert.DoesNotContain("mt_wrong_token", failure.Message); // arguments (tokens) are never echoed into diagnostics

        // The CLI's own lines are in the timeline, each as its own line and in the order they happened.
        var timeline = gateway.Timeline!;
        var rendered = timeline.Render();
        Assert.Contains("stdout: Requesting tunnel for your account...", failure.Message);
        Assert.Contains("stderr: The gateway rejected the tunnel (unauthorized)", failure.Message);
        Assert.DoesNotContain("System.Char[]", rendered);
        Assert.DoesNotContain("System.Char[]", failure.Message);
        var requesting = timeline.FirstMilestone("stdout: Requesting tunnel for your account...");
        var upgradeRequest = timeline.FirstMilestone("conn 1: WebSocket upgrade request received");
        var rejectedLine = timeline.FirstMilestone("stderr: The gateway rejected the tunnel (unauthorized)");
        var exited = timeline.FirstMilestone($"CLI exited with code {ExitCodes.Rejected}");
        Assert.True(requesting is { } r && upgradeRequest is { } u && rejectedLine is { } e && exited is { } x && r <= u && u <= e && e <= x, rendered);
        Assert.Null(timeline.FirstMilestone("stdout: Forwarding:")); // a rejected tunnel never reaches Forwarding
    }

    [Fact]
    public async Task Choosing_a_subdomain_without_login_explains_that_an_account_is_needed()
    {
        await using var gateway = await StartGatewayAsync(AnonymousEnabled());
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
        await using var gateway = await StartGatewayAsync(TestTokens.GatewaySettings());
        await using var cli = Http(gateway, "1");

        Assert.Equal(ExitCodes.Rejected, await cli.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Contains("requires an account", cli.Error.ToString());
    }

    [Fact]
    public async Task An_expired_temporary_tunnel_stops_the_cli_with_an_explanation()
    {
        await using var gateway = await StartGatewayAsync(AnonymousEnabled(("Gateway:AnonymousTunnels:MaxDuration", "00:00:02")));
        await using var cli = Http(gateway, "1");
        await cli.PublicUrlAsync();

        Assert.Equal(ExitCodes.Rejected, await cli.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains("maximum duration", cli.Error.ToString());
        Assert.Single(Regex.Matches(cli.Output.ToString(), "Forwarding:")); // did not silently start a new tunnel
    }

    /// <summary>The CLI writes from several threads; StringWriter alone is not thread-safe. Reports each completed line as it is written.</summary>
    private sealed class SyncWriter(Action<string>? onLine = null) : StringWriter
    {
        private readonly object _gate = new();
        private readonly StringBuilder _line = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_gate)
            {
                base.Write(value);
                Track(value.ToString());
            }
        }

        public override void Write(string? value)
        {
            lock (_gate)
            {
                base.Write(value);
                Track(value);
            }
        }

        public override void Write(char[] buffer, int index, int count)
        {
            lock (_gate)
            {
                base.Write(buffer, index, count);
                Track(new string(buffer, index, count));
            }
        }

        public override void WriteLine(string? value)
        {
            lock (_gate)
            {
                base.Write(value);
                base.Write(CoreNewLine);
                // CoreNewLine is a char[]: concatenating it to a string would add the text "System.Char[]".
                Track(value);
                Track(new string(CoreNewLine));
            }
        }

        /// <summary>Called with the lock held; the callback only appends to the timeline, which has its own lock.</summary>
        private void Track(string? written)
        {
            if (onLine is null || written is null)
            {
                return;
            }

            foreach (var c in written)
            {
                if (c == '\n')
                {
                    onLine(_line.ToString().TrimEnd('\r'));
                    _line.Clear();
                }
                else
                {
                    _line.Append(c);
                }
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
