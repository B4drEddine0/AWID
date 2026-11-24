using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Awid.Gateway;

namespace Awid.Tests.Infrastructure;

/// <summary>Runs the real gateway on Kestrel with an ephemeral loopback port.</summary>
public sealed class GatewayHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly IDisposable? _registrationListener;

    private GatewayHost(WebApplication app, Uri baseUri, TunnelTimeline? timeline, IDisposable? registrationListener)
    {
        _app = app;
        BaseUri = baseUri;
        Timeline = timeline;
        _registrationListener = registrationListener;
    }

    public Uri BaseUri { get; }

    /// <summary>What this gateway observed (upgrade accepted, first bytes, registration outcome); null unless requested at start.</summary>
    public TunnelTimeline? Timeline { get; }

    public IServiceProvider Services => _app.Services;

    public Uri WebSocketUri => new($"ws://{BaseUri.Authority}/tunnel");

    public static async Task<GatewayHost> StartAsync(
        IDictionary<string, string?>? settings = null,
        int port = 0,
        Action<IServiceCollection>? configureServices = null,
        TunnelTimeline? timeline = null)
    {
        var services = configureServices;
        if (timeline is not null)
        {
            services = collection =>
            {
                configureServices?.Invoke(collection);
                GatewayTimelineHooks.Install(collection, timeline);
            };
        }

        var app = GatewayApplication.Create(
            ["--environment", "Testing"],
            builder =>
            {
                builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
                builder.Configuration.AddInMemoryCollection(settings ?? new Dictionary<string, string?>());
            },
            // postConfigure runs after AddGatewayControlPlane so test overrides win over production registrations.
            services);

        var listener = timeline is null
            ? null
            : GatewayTimelineHooks.ListenToRegistrations(app.Services.GetRequiredService<IMeterFactory>(), timeline);
        try
        {
            await GatewayApplication.MigrateIfConfiguredAsync(app);
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>()
                .Features.GetRequiredFeature<IServerAddressesFeature>()
                .Addresses.First();
            return new GatewayHost(app, new Uri(address), timeline, listener);
        }
        catch
        {
            listener?.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _registrationListener?.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
