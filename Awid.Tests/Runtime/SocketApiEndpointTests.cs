using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Awid.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>
/// The REAL endpoint code (<see cref="SocketApiEndpoints"/>) served by a real Kestrel on a real Unix socket and called over it, the way the
/// Deploy API calls it, with the in-memory Docker and Caddy behind it. Covers the status codes, the delete that half-fails (H1) and the
/// health endpoint (M2).
/// </summary>
public sealed class SocketApiEndpointTests
{
    private sealed class ApiHost : IAsyncDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("awid-api-").FullName;
        private WebApplication _app = null!;
        public HttpClient Client { get; private set; } = null!;
        public Rig Rig { get; } = new();

        public static async Task<ApiHost> StartAsync(Action<Rig>? setup = null)
        {
            var host = new ApiHost();
            setup?.Invoke(host.Rig);
            var path = Path.Combine(host._dir, "api.sock");

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(path));
            builder.Logging.ClearProviders();
            host._app = builder.Build();
            SocketApiEndpoints.Map(host._app, host.Rig.Deployments, host.Rig.Containers, host.Rig.Registry, host.Rig.Inventory, host.Rig.Diagnostics, host.Rig.Gate, Options.Create(host.Rig.Options), NullLogger.Instance);
            await host._app.StartAsync();

            host.Client = new HttpClient(new SocketsHttpHandler
            {
                ConnectCallback = async (_, ct) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                },
            }) { BaseAddress = new Uri("http://runtime/"), Timeout = TimeSpan.FromSeconds(10) };
            return host;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            try { Directory.Delete(_dir, true); } catch (IOException) { }
        }
    }

    private static string StatusOf(JsonElement body)
    {
        var status = body.GetProperty("status");
        return status.ValueKind == JsonValueKind.Number ? ((DeploymentStatus)status.GetInt32()).ToString() : status.GetString()!;
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    // ---- start -------------------------------------------------------------------------------------------------------------------

    [LinuxFact]
    public async Task A_valid_start_returns_201_with_the_public_url()
    {
        await using var api = await ApiHost.StartAsync();
        var response = await api.Client.PostAsJsonAsync("/deployments", Rig.Request(Rig.A));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("https://my-app.awid.tech", (await JsonOf(response)).GetProperty("publicUrl").GetString());
        Assert.NotNull(api.Rig.CaddyAdmin.Route(Rig.A));
    }

    [LinuxFact]
    public async Task An_invalid_id_or_a_zero_limit_is_a_400_and_docker_is_never_called()
    {
        await using var api = await ApiHost.StartAsync();

        var badId = await api.Client.PostAsJsonAsync("/deployments", Rig.Request("--help"));
        var zeroPids = await api.Client.PostAsJsonAsync("/deployments", Rig.Request(Rig.A) with { PidsLimit = 0 });
        var nanCpu = await api.Client.PostAsJsonAsync("/deployments", new { deploymentId = Rig.A, deploymentName = "my-app", imageRef = "registry.invalid/x@sha256:" + new string('0', 64), cpuCores = "NaN" });

        Assert.Equal(HttpStatusCode.BadRequest, badId.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, zeroPids.StatusCode);
        Assert.Contains("PID", await zeroPids.Content.ReadAsStringAsync());
        Assert.True(nanCpu.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity);   // "NaN" is not even a number in JSON
        Assert.Empty(api.Rig.Docker.Calls);
    }

    [LinuxFact]
    public async Task The_conflicts_are_409_and_a_closed_firewall_is_503()
    {
        await using var api = await ApiHost.StartAsync();
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("/deployments", Rig.Request(Rig.A))).StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await api.Client.PostAsJsonAsync("/deployments", Rig.Request(Rig.A))).StatusCode);                         // same deployment
        Assert.Equal(HttpStatusCode.Conflict, (await api.Client.PostAsJsonAsync("/deployments", Rig.Request(Rig.B, "my-app"))).StatusCode);               // same hostname
        Assert.Equal(HttpStatusCode.Conflict, (await api.Client.PostAsJsonAsync("/deployments", Rig.Request(Rig.CollidesWithA, "other-app"))).StatusCode); // same bridge prefix

        api.Rig.Gate.Ok = false;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await api.Client.PostAsJsonAsync("/deployments", Rig.Request(Rig.C, "app-c"))).StatusCode);
    }

    // ---- delete (H1) ---------------------------------------------------------------------------------------------------------------

    [LinuxFact]
    public async Task A_delete_whose_network_removal_fails_is_a_500_reports_stopping_is_not_resurrected_and_the_retry_completes()
    {
        await using var api = await ApiHost.StartAsync();
        await api.Client.PostAsJsonAsync("/deployments", Rig.Request(Rig.A));
        api.Rig.Registry.RecordSuccess(Rig.A);
        api.Rig.Probe.AllUnhealthy = true;
        api.Rig.Docker.Faults["DeleteNetworkAsync"] = new InvalidOperationException("injected: network removal failed");

        var failed = await api.Client.DeleteAsync($"/deployments/{Rig.A}");
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);

        var status = await api.Client.GetAsync($"/deployments/{Rig.A}");
        Assert.Equal("Stopping", StatusOf(await JsonOf(status)));          // reported, not "running" and not "not found"

        for (var i = 0; i < 4; i++) await api.Rig.Health.RunOnceAsync(default);   // an unhealthy "Stopping" deployment must stay stopped
        Assert.Equal(1, api.Rig.Docker.Calls.Count(c => c.StartsWith("Containers.Create")));
        Assert.Null(api.Rig.CaddyAdmin.Route(Rig.A));

        var retry = await api.Client.DeleteAsync($"/deployments/{Rig.A}");
        Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.Client.GetAsync($"/deployments/{Rig.A}")).StatusCode);
    }

    [LinuxFact]
    public async Task Deleting_an_unknown_deployment_is_204_and_an_invalid_id_is_400()
    {
        await using var api = await ApiHost.StartAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await api.Client.DeleteAsync($"/deployments/{Rig.A}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.Client.DeleteAsync("/deployments/..%2f..%2fetc")).StatusCode);
    }

    // ---- reads --------------------------------------------------------------------------------------------------------------------

    [LinuxFact]
    public async Task Status_and_logs_reject_ids_that_could_inject_arguments()
    {
        await using var api = await ApiHost.StartAsync();
        foreach (var bad in new[] { "--help", "-f", "abc123", "0123456789ABCDEF0123456789ABCDEF" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await api.Client.GetAsync($"/deployments/{bad}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await api.Client.GetAsync($"/deployments/{bad}/logs")).StatusCode);
        }
    }

    [LinuxFact]
    public async Task A_running_deployment_reports_its_state_and_an_unknown_one_is_404()
    {
        await using var api = await ApiHost.StartAsync();
        await api.Client.PostAsJsonAsync("/deployments", Rig.Request(Rig.A));

        var known = await JsonOf(await api.Client.GetAsync($"/deployments/{Rig.A}"));
        Assert.Equal("Starting", StatusOf(known));
        Assert.Equal(HttpStatusCode.NotFound, (await api.Client.GetAsync($"/deployments/{Rig.B}")).StatusCode);
    }

    // ---- health (M2) ----------------------------------------------------------------------------------------------------------------

    [LinuxFact]
    public async Task Health_is_200_while_the_firewall_is_verified_and_503_with_the_reason_when_it_is_not()
    {
        await using var api = await ApiHost.StartAsync();

        var ok = await api.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("verified", (await JsonOf(ok)).GetProperty("firewall").GetString());

        api.Rig.Gate.Ok = false;
        var degraded = await api.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, degraded.StatusCode);
        var body = await JsonOf(degraded);
        Assert.Equal("degraded", body.GetProperty("status").GetString());
        Assert.Contains("not verified", body.GetProperty("firewall").GetString(), StringComparison.OrdinalIgnoreCase);
    }
}
