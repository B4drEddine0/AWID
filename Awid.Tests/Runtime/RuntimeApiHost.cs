using System.Net.Http.Json;
using System.Net.Sockets;
using Awid.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>The real endpoint code on a real Unix socket (Linux), in front of a <see cref="Rig"/>; called the way the Deploy API calls it.</summary>
internal sealed class RuntimeApiHost : IAsyncDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("awid-api-").FullName;
    private WebApplication _app = null!;
    public HttpClient Client { get; private set; } = null!;
    public Rig Rig { get; private set; } = null!;

    public static async Task<RuntimeApiHost> StartAsync(Rig rig)
    {
        var host = new RuntimeApiHost { Rig = rig };
        var path = Path.Combine(host._dir, "api.sock");

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(path));
        builder.Logging.ClearProviders();
        host._app = builder.Build();
        SocketApiEndpoints.Map(host._app, rig.Deployments, rig.Containers, rig.Registry, rig.Inventory, rig.Diagnostics, rig.Gate, Options.Create(rig.Options), NullLogger.Instance);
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

    public Task<HttpResponseMessage> PostAsync(StartRequest request) => Client.PostAsJsonAsync("deployments", request);
    public Task<HttpResponseMessage> PutAsync(string id, StartRequest request) => Client.PutAsJsonAsync($"deployments/{id}", request);
    public Task<HttpResponseMessage> GetAsync(string id) => Client.GetAsync($"deployments/{id}");
    public Task<HttpResponseMessage> DeleteAsync(string id) => Client.DeleteAsync($"deployments/{id}");

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}
