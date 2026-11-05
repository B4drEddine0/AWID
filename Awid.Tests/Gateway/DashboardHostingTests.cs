using System.Net;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

public sealed class DashboardHostingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("awid-dashboard").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Gateway_serves_dashboard_with_security_headers_and_spa_fallback()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "index.html"), "<!doctype html><title>AWID</title>");
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(new Dictionary<string, string?> { ["Gateway:DashboardPath"] = _root }));
        await using var local = await LocalApp.StartAsync();
        await using var tunnel = await RunningTunnel.StartAsync(gateway, local.Origin);
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };

        using var root = await http.GetAsync("/");
        Assert.Contains("<title>AWID</title>", await root.Content.ReadAsStringAsync());
        Assert.Contains("frame-ancestors 'none'", root.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", root.Headers.GetValues("X-Content-Type-Options").Single());

        // Client-side routes: the dashboard under /dashboard, the pre-/dashboard addresses it redirects from,
        // and the CLI's browser-login page, whose URL the gateway generates.
        foreach (var path in new[] { "/tokens", "/dashboard", "/dashboard/tokens", "/activate?code=ABCD-EFGH" })
        {
            using var clientRoute = await http.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, clientRoute.StatusCode);
            Assert.Contains("<title>AWID</title>", await clientRoute.Content.ReadAsStringAsync());
        }

        using var unknownApi = await http.GetAsync("/api/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, unknownApi.StatusCode);

        // Tunnel responses are the developer's: the gateway must not inject its own CSP or serve the dashboard there.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = tunnel.Host;
        using var tunnelled = await http.SendAsync(request);
        Assert.Equal("Hello from my local application!", await tunnelled.Content.ReadAsStringAsync());
        Assert.False(tunnelled.Headers.Contains("Content-Security-Policy"));
    }

    [Fact]
    public async Task Distribution_paths_never_fall_back_to_the_dashboard_and_stay_the_apps_on_tunnel_hosts()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "index.html"), "<!doctype html><title>AWID</title>");
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(new Dictionary<string, string?> { ["Gateway:DashboardPath"] = _root }));
        await using var local = await LocalApp.StartAsync();
        await using var tunnel = await RunningTunnel.StartAsync(gateway, local.Origin);
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };

        // On the gateway's own host Caddy serves these from release storage. If one reaches the gateway anyway,
        // it must be a 404: 'irm https://awid.dev/install.ps1 | iex' would otherwise try to run the dashboard's HTML.
        foreach (var path in new[] { "/install.ps1", "/INSTALL.PS1", "/releases/latest.json", "/releases/v/0.1.1/manifest.json", "/releases" })
        {
            using var response = await http.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.DoesNotContain("<title>AWID</title>", await response.Content.ReadAsStringAsync());
            Assert.True(response.Headers.Contains("Content-Security-Policy"), "the gateway itself answered");
        }

        // On a tunnel host the same paths are the developer's app: the request goes through the tunnel (the test
        // app has no such route, so it answers 404 itself, without the gateway's own headers).
        foreach (var path in new[] { "/install.ps1", "/releases/latest.json" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Host = tunnel.Host;
            using var tunnelled = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, tunnelled.StatusCode);
            Assert.False(tunnelled.Headers.Contains("Content-Security-Policy"), $"{path} on a tunnel host must reach the app");
        }
        using var echo = new HttpRequestMessage(HttpMethod.Get, "/echo/releases/latest.json");
        echo.Headers.Host = tunnel.Host;
        using var echoed = await http.SendAsync(echo);
        Assert.Equal(HttpStatusCode.OK, echoed.StatusCode);
    }
}
