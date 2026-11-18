using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Awid.Deploy;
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
/// Tests for <see cref="GatewayTokenAuthFilter"/>.
/// These use a real Kestrel listener on a loopback port and do not require a database.
/// </summary>
public sealed class GatewayTokenAuthTests
{
    private const string TestSecret = "test-gateway-secret-12345";
    private static readonly string TestSecretHash =
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(TestSecret))).ToLowerInvariant();

    private static async Task<(WebApplication App, HttpClient Client)> StartAppAsync(string tokenHash)
    {
        var builder = WebApplication.CreateBuilder(["--environment", "Testing"]);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        builder.Services.Configure<DeployOptions>(o =>
        {
            o.GatewayDeployServiceTokenSha256 = tokenHash;
        });
        builder.Services.AddScoped<GatewayTokenAuthFilter>();

        var app = builder.Build();

        app.MapGet("/test", () => Results.Ok(new { ok = true }))
            .AddEndpointFilter<GatewayTokenAuthFilter>();

        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>()
            .Features.GetRequiredFeature<IServerAddressesFeature>()
            .Addresses.First();

        var client = new HttpClient { BaseAddress = new Uri(address) };
        return (app, client);
    }

    [Fact]
    public async Task Returns_200_with_correct_token()
    {
        var (app, client) = await StartAppAsync(TestSecretHash);
        await using var _ = app;
        using var __ = client;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestSecret);
        var response = await client.GetAsync("/test");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Returns_401_with_wrong_token()
    {
        var (app, client) = await StartAppAsync(TestSecretHash);
        await using var _ = app;
        using var __ = client;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        var response = await client.GetAsync("/test");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Returns_401_with_no_auth_header()
    {
        var (app, client) = await StartAppAsync(TestSecretHash);
        await using var _ = app;
        using var __ = client;

        var response = await client.GetAsync("/test");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Returns_401_with_malformed_bearer()
    {
        var (app, client) = await StartAppAsync(TestSecretHash);
        await using var _ = app;
        using var __ = client;

        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "NotBearer abc");
        var response = await client.GetAsync("/test");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Returns_401_with_near_miss_token()
    {
        var (app, client) = await StartAppAsync(TestSecretHash);
        await using var _ = app;
        using var __ = client;

        // One character different — constant-time comparison must still reject
        var nearMiss = TestSecret[..^1] + "X";
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", nearMiss);
        var response = await client.GetAsync("/test");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Returns_404_when_token_not_configured()
    {
        // Empty hash → not configured → 404
        var (app, client) = await StartAppAsync("");
        await using var _ = app;
        using var __ = client;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestSecret);
        var response = await client.GetAsync("/test");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
