using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Awid.Tests.Deploy;

/// <summary>
/// The Deploy API's entitlement lookup against a Core that answers with a redirect. The Deploy API runs with <c>realCoreApi: true</c>, i.e. the production
/// client registration (no automatic redirects) talking over real HTTP. A redirect is not an entitlement: the request must be refused and nothing may be
/// stored or started, and the redirect target, which here would grant everything, must never be contacted (it would also have been sent the service token).
/// </summary>
public sealed class CoreApiRedirectTests
{
    private const string CoreSecret = "redirect-test-core-secret";

    private sealed record Seen(string Method, string Path, string? Authorization);

    private sealed class Server : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly List<Seen> _requests = [];

        private Server(WebApplication app, string address)
        {
            _app = app;
            Address = address;
        }

        public string Address { get; }

        public IReadOnlyList<Seen> Requests { get { lock (_requests) return [.. _requests]; } }

        public static async Task<Server> StartAsync(Action<WebApplication> map)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            Server? self = null;
            app.Use(async (context, next) =>
            {
                lock (self!._requests) self._requests.Add(new Seen(context.Request.Method, context.Request.Path, context.Request.Headers.Authorization.ToString()));
                await next(context);
            });
            map(app);
            await app.StartAsync();
            self = new Server(app, app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First());
            return self;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    /// <summary>What the Core answers for a user with beta access, at the limits the test request fits in.</summary>
    private static readonly object Granted = new { deploy = new { maxDeployments = 2, maxMemoryMb = 256, maxCpuCores = 0.5, maxDiskMb = 512 } };

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task A_redirect_during_the_entitlement_lookup_fails_closed(int status)
    {
        // The destination would grant everything to anyone: if the redirect were followed, the deployment would be created.
        await using var destination = await Server.StartAsync(app => app.MapFallback(() => Results.Json(Granted)));
        await using var core = await Server.StartAsync(app => app.MapGet("/api/internal/users/{id}/entitlements", (HttpContext context) =>
        {
            context.Response.Headers.Location = $"{destination.Address}/granted";
            return Results.StatusCode(status);
        }));
        await using var deploy = DeployApp.Start(options =>
        {
            options.CoreUrl = core.Address;
            options.DeployCoreServiceSecret = CoreSecret;
        }, realCoreApi: true);

        using var request = deploy.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody());
        using var response = await deploy.Client.SendAsync(request);

        // Rejected and said so: the access could not be checked (a redirect is not an answer), which is not the same as "no beta access".
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Access could not be checked", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("title").GetString());

        // The lookup really was asked of the Core (the test is not vacuous), with the service token ...
        var lookup = Assert.Single(core.Requests);
        Assert.Equal((HttpMethod.Get.Method, $"Bearer {CoreSecret}"), (lookup.Method, lookup.Authorization));
        Assert.EndsWith("/entitlements", lookup.Path);

        // ... nothing was stored or started, and the redirect target was never contacted.
        Assert.Empty(deploy.Repo.All);
        Assert.Empty(deploy.Runtime.StartCalls);
        Assert.Empty(destination.Requests);
    }

    [Fact]
    public async Task Control_the_same_request_succeeds_when_the_core_grants_the_entitlement_directly()
    {
        await using var core = await Server.StartAsync(app => app.MapGet("/api/internal/users/{id}/entitlements", () => Results.Json(Granted)));
        await using var deploy = DeployApp.Start(options =>
        {
            options.CoreUrl = core.Address;
            options.DeployCoreServiceSecret = CoreSecret;
        }, realCoreApi: true);

        using var request = deploy.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody());
        using var response = await deploy.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);   // so the refusals above come from the redirect, not from the request
        Assert.Single(deploy.Repo.All);
        Assert.Single(deploy.Runtime.StartCalls);
    }
}
