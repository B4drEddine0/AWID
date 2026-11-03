using System.Net;
using System.Net.Http.Json;
using Awid.Gateway.ControlPlane;
using Awid.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Awid.Tests.Gateway;

/// <summary>AWID was called MyTunnel. Deployments configured with the old names keep working.</summary>
public sealed class LegacyNameCompatibilityTests
{
    [Theory]
    [InlineData("Host=current", "Host=legacy", "Host=current")]
    [InlineData(null, "Host=legacy", "Host=legacy")]
    [InlineData(" ", "Host=legacy", "Host=legacy")]
    [InlineData("Host=current", null, "Host=current")]
    [InlineData(null, null, null)]
    public void The_awid_connection_string_wins_and_the_mytunnel_one_is_the_fallback(string? current, string? legacy, string? expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Awid"] = current,
                ["ConnectionStrings:MyTunnel"] = legacy,
            })
            .Build();

        Assert.Equal(expected, configuration.GetControlPlaneConnectionString());
    }

    [PostgresFact]
    public async Task A_gateway_configured_with_ConnectionStrings_MyTunnel_still_runs_the_control_plane()
    {
        await using var host = await ControlPlaneHost.StartAsync(connectionStringName: "MyTunnel");
        using var anonymous = host.CreateClient();
        using var me = await anonymous.Http.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);   // 404 would mean the control plane is off

        using var alice = await host.CreateUserAsync("alice@example.com");
        using var token = await alice.Http.PostAsJsonAsync("/api/tokens", new { name = "cli" });
        Assert.Equal(HttpStatusCode.Created, token.StatusCode);
    }
}
