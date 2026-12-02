using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>Runs only when the real test Caddy's HTTPS listener is reachable too: AWID_TEST_CADDY_HTTPS=host:port (as AWID_TEST_CADDY_ADMIN).</summary>
public sealed class CaddyHttpsFactAttribute : FactAttribute
{
    public static string? Endpoint => Environment.GetEnvironmentVariable("AWID_TEST_CADDY_HTTPS") is { Length: > 0 } e ? e : null;

    public CaddyHttpsFactAttribute()
    {
        if (CaddyFactAttribute.Endpoint is null || Endpoint is null) Skip = "set AWID_TEST_CADDY_ADMIN and AWID_TEST_CADDY_HTTPS (a real Caddy with local_certs) to run these.";
    }
}

/// <summary>
/// INTEGRATION: custom host names on a deployment's route, against a REAL Caddy (the pinned image and the repository's Caddyfile; the test variant issues every
/// certificate from Caddy's internal CA - <c>local_certs</c> - so nothing is ever requested from Let's Encrypt for a name the test does not own). Shows that Caddy accepts
/// a multi-host route, that a custom host is routed to the deployment's upstream and stops being routed when removed, that a second deployment cannot take a custom
/// host, and that a certificate a browser would not trust is never reported ready.
/// </summary>
public sealed class CaddyCustomDomainIntegrationTests
{
    private static CaddyClient NewClient(RuntimeOptions? options = null)
    {
        var parts = CaddyFactAttribute.Endpoint!.Split(':');
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(parts[0], int.Parse(parts[1]), ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        return new CaddyClient(new HandlerFactory(handler), new FakeGate(), Options.Create(options ?? new RuntimeOptions()), new KeyedLocks(), NullLogger<CaddyClient>.Instance);
    }

    private static string NewId() => Guid.NewGuid().ToString("N");
    private static string Host(string label) => $"{label}-{Guid.NewGuid().ToString("N")[..8]}.example.com";

    /// <summary>An HTTPS request for <paramref name="host"/> (as SNI and Host) to the test Caddy, accepting any certificate: the status, or null when TLS or the connection failed.</summary>
    private static async Task<HttpStatusCode?> RequestAsync(string host)
    {
        var parts = CaddyHttpsFactAttribute.Endpoint!.Split(':');
        using var http = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(parts[0], int.Parse(parts[1]), ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        }) { Timeout = TimeSpan.FromSeconds(20) };
        try
        {
            using var response = await http.GetAsync($"https://{host}/");
            return response.StatusCode;
        }
        catch (HttpRequestException) { return null; }
    }

    /// <summary>The fields the Caddyfile's access-log filter must delete, for every host.</summary>
    private static readonly string[] SensitiveLogFields =
        ["request>uri", "request>headers", "request>tls", "request>remote_ip", "request>remote_port", "request>client_ip", "resp_headers"];

    private static async Task<JsonElement> ConfigAsync(string path)
    {
        var parts = CaddyFactAttribute.Endpoint!.Split(':');
        using var http = new HttpClient(new SocketsHttpHandler { ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(parts[0], int.Parse(parts[1]), ct);
            return new NetworkStream(socket, ownsSocket: true);
        } });
        return JsonDocument.Parse(await http.GetStringAsync($"http://localhost/config/{path}")).RootElement.Clone();
    }

    private static string[] DeletedFields(JsonElement logger) =>
        logger.GetProperty("encoder").GetProperty("fields").EnumerateObject().Where(f => f.Value.GetProperty("filter").GetString() == "delete").Select(f => f.Name).Order().ToArray();

    [CaddyFact]
    public async Task Every_host_without_its_own_logger_uses_a_logger_that_deletes_the_same_sensitive_fields_as_the_awid_names()
    {
        var logs = await ConfigAsync("apps/http/servers/deploy/logs");
        var awidLogger = logs.GetProperty("logger_names").GetProperty("*.awid.tech")[0].GetString()!;
        var defaultLogger = logs.GetProperty("default_logger_name").GetString()!;   // custom domains and unknown names: not in logger_names

        var awidFields = DeletedFields(await ConfigAsync($"logging/logs/{awidLogger}"));
        var defaultFields = DeletedFields(await ConfigAsync($"logging/logs/{defaultLogger}"));
        Assert.Equal(SensitiveLogFields.Order().ToArray(), awidFields);
        Assert.Equal(awidFields, defaultFields);
    }

    [CaddyHttpsFact]
    public async Task A_name_on_no_route_still_fails_the_tls_handshake_the_catch_all_site_enables_no_certificate()
    {
        var probe = await CertificateProbe.ProbeAsync(Host("nobody"), CaddyHttpsFactAttribute.Endpoint!, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10), default);
        Assert.Equal("pending", probe.Status);   // the handshake was refused: no certificate exists or is obtained for it
    }

    /// <summary>The test Caddy's container, whose output (the access log) a test may read: AWID_TEST_CADDY_CONTAINER.</summary>
    private static string? Container => Environment.GetEnvironmentVariable("AWID_TEST_CADDY_CONTAINER") is { Length: > 0 } c ? c : null;

    private static async Task<string> ContainerLogAsync(string container)
    {
        var start = new System.Diagnostics.ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "logs", "--since", "2m", container }) start.ArgumentList.Add(a);
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return await stdout + await stderr;
    }

    [CaddyHttpsFact]
    public async Task A_custom_domain_request_is_logged_like_an_awid_request_without_uri_query_headers_cookies_addresses_or_tls_details()
    {
        if (Container is not { } container) return;   // needs the container's output (CI sets AWID_TEST_CADDY_CONTAINER)
        var client = NewClient();
        var id = NewId();
        var label = "integ-log-" + Guid.NewGuid().ToString("N")[..6];
        var custom = Host("logged");
        var marker = Guid.NewGuid().ToString("N");
        try
        {
            client.SetCustomHostnames(id, [custom]);
            await client.UpsertRouteAsync(id, label, "172.31.2.11", 8080, default);
            foreach (var host in new[] { custom, $"{label}.awid.tech", Host("unrouted") })
            {
                var parts = CaddyHttpsFactAttribute.Endpoint!.Split(':');
                using var http = new HttpClient(new SocketsHttpHandler
                {
                    ConnectCallback = async (_, ct) =>
                    {
                        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                        await socket.ConnectAsync(parts[0], int.Parse(parts[1]), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    },
                    SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true, TargetHost = host == custom || host.EndsWith(".awid.tech") ? host : $"{label}.awid.tech" },
                }) { Timeout = TimeSpan.FromSeconds(20) };
                for (var i = 0; i < 20; i++)   // the internal CA issues the custom name's certificate right after the route appears
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/reset?token=QS-{marker}");
                    request.Headers.TryAddWithoutValidation("Cookie", $"session=CK-{marker}");
                    request.Headers.TryAddWithoutValidation("Authorization", $"Bearer AU-{marker}");
                    request.Headers.TryAddWithoutValidation("X-Api-Key", $"HK-{marker}");
                    try { using var response = await http.SendAsync(request); break; }
                    catch (HttpRequestException) { await Task.Delay(500); }
                }
            }
            await Task.Delay(1500);   // the log is written after the response

            var lines = (await ContainerLogAsync(container)).Split('\n').Where(l => l.Contains("\"http.log.access", StringComparison.Ordinal)).ToList();
            var all = string.Join('\n', lines);
            Assert.DoesNotContain(marker, all);   // no query string, cookie, authorization or other header value, for any host
            foreach (var host in new[] { custom, $"{label}.awid.tech" })
            {
                var line = lines.LastOrDefault(l => l.Contains($"\"host\":\"{host}", StringComparison.Ordinal));
                Assert.True(line is not null, $"no access-log line for {host}");
                var request = JsonDocument.Parse(line!).RootElement.GetProperty("request");
                foreach (var field in new[] { "uri", "headers", "tls", "remote_ip", "remote_port", "client_ip" }) Assert.False(request.TryGetProperty(field, out _), $"{host}: {field} logged");
                Assert.False(JsonDocument.Parse(line!).RootElement.TryGetProperty("resp_headers", out _), $"{host}: response headers logged");
            }
        }
        finally { await client.RemoveRouteAsync(id, default); }
    }

    [CaddyFact]
    public async Task Caddy_accepts_a_multi_host_route_lists_every_host_and_refuses_a_custom_host_to_a_second_deployment()
    {
        var client = NewClient();
        var (a, b) = (NewId(), NewId());
        var custom = Host("shop");
        try
        {
            client.SetCustomHostnames(a, [custom]);
            await client.UpsertRouteAsync(a, "integ-dom-a", "172.31.2.5", 8080, default);
            var route = (await client.ListManagedRoutesAsync(default)).Single(r => r.DeploymentId == a);
            Assert.Equal(["integ-dom-a.awid.tech", custom], route.Hosts);

            client.SetCustomHostnames(b, [custom]);
            await Assert.ThrowsAsync<CaddyClient.HostnameInUseException>(() => client.UpsertRouteAsync(b, "integ-dom-b", "172.31.2.6", 8080, default));
            Assert.DoesNotContain(await client.ListManagedRoutesAsync(default), r => r.DeploymentId == b);
        }
        finally
        {
            await client.RemoveRouteAsync(a, default);
            await client.RemoveRouteAsync(b, default);
        }
    }

    [CaddyHttpsFact]
    public async Task A_custom_host_reaches_the_deployments_upstream_only_while_it_is_on_the_route_and_an_untrusted_certificate_is_never_ready()
    {
        var client = NewClient();
        var id = NewId();
        var custom = Host("live");
        try
        {
            // Not on any route: Caddy has no certificate and no route for it.
            Assert.NotEqual(HttpStatusCode.BadGateway, await RequestAsync(custom));

            client.SetCustomHostnames(id, [custom]);
            await client.UpsertRouteAsync(id, "integ-dom-live", "172.31.2.9", 8080, default);   // an upstream that does not answer: a routed request ends in 502
            HttpStatusCode? routed = null;
            for (var i = 0; i < 20 && routed != HttpStatusCode.BadGateway; i++)   // the internal CA issues the certificate right after the route appears
            {
                routed = await RequestAsync(custom);
                if (routed != HttpStatusCode.BadGateway) await Task.Delay(500);
            }
            Assert.Equal(HttpStatusCode.BadGateway, routed);   // matched this deployment's route and was proxied to its upstream

            // Caddy's internal CA is not trusted by a browser: the probe says "invalid", never "issued".
            var probe = await CertificateProbe.ProbeAsync(custom, CaddyHttpsFactAttribute.Endpoint!, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10), default);
            Assert.Equal("invalid", probe.Status);

            // Removed from the route: requests for it no longer reach the upstream.
            client.SetCustomHostnames(id, []);
            await client.UpsertRouteAsync(id, "integ-dom-live", "172.31.2.9", 8080, default);
            Assert.NotEqual(HttpStatusCode.BadGateway, await RequestAsync(custom));
            Assert.Equal(HttpStatusCode.BadGateway, await RequestAsync("integ-dom-live.awid.tech"));   // the deployment's own name is still served
        }
        finally { await client.RemoveRouteAsync(id, default); }
    }
}
