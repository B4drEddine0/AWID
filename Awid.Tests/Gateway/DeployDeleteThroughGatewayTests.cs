using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awid.ControlPlane.Services;
using Awid.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Awid.Tests.Gateway;

/// <summary>
/// Stage 1.3: a Deploy API that answers a delete with 202 (recorded, pending) or 204 (confirmed), behind the REAL Gateway proxy (real session or CLI-token
/// authentication, CSRF and email gates, a real database for the audit trail), called by a browser-like client and by the CLI's client class. The proxy must
/// preserve the status and the body, the audit trail must not call a pending delete "deleted", and the CLI must not claim a pending delete is done.
/// NOTE: a real CLI authenticates with a bearer token, which the Gateway's deploy proxy does not accept today (401); that is reported separately.
/// </summary>
public sealed class DeployDeleteThroughGatewayTests
{


    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>The Deploy API as the Gateway sees it: DELETE answers whatever <paramref name="answer"/> says (and the calls are recorded).</summary>
    private static async Task<(WebApplication Api, string Url, List<string> Calls)> StartFakeDeployApiAsync(Func<int, IResult> answer)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var api = builder.Build();
        var calls = new List<string>();
        var n = 0;
        api.MapDelete("/api/deploy/deployments/{id}", (string id) => { lock (calls) calls.Add(id); return answer(Interlocked.Increment(ref n)); });
        await api.StartAsync();
        var url = api.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
        return (api, url, calls);
    }

    private static Dictionary<string, string?> GatewayWith(string secret, string deployApiUrl) => new()
    {
        ["Gateway:GatewayDeployServiceTokenSha256"] = Sha256(secret),
        ["Gateway:GatewayDeployServiceSecret"] = secret,
        ["Gateway:DeployApiUrl"] = deployApiUrl,
    };

    private static async Task<List<string>> AuditTypesAsync(ControlPlaneHost host)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        return await db.AuditEvents.Where(a => a.Type.StartsWith("deploy.")).OrderBy(a => a.CreatedAt).Select(a => a.Type).ToListAsync();
    }

    // ---- through the proxy, browser-like client --------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_202_from_the_deploy_api_reaches_the_client_as_a_202_with_its_body_and_is_audited_as_pending()
    {
        var (api, url, calls) = await StartFakeDeployApiAsync(_ => Results.Json(new { deploymentId = "dep-1", status = "deleting" }, statusCode: 202));
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith("gw-202", url));
        var user = await host.CreateUserAsync("gw202@example.com");

        using var response = await user.Http.DeleteAsync("/api/deploy/deployments/dep-1");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);                                 // preserved, not turned into 200/204
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("deleting", body.GetProperty("status").GetString());
        Assert.Equal(["dep-1"], calls);

        var types = await AuditTypesAsync(host);
        Assert.Equal([AuditTypes.DeployDeletePending], types);                                       // recorded as pending ...
        Assert.DoesNotContain(AuditTypes.DeployDeleted, types);                                      // ... never as "deleted"
    }

    [PostgresFact]
    public async Task A_204_from_the_deploy_api_reaches_the_client_as_a_204_and_is_audited_as_deleted()
    {
        var (api, url, _) = await StartFakeDeployApiAsync(_ => Results.NoContent());
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith("gw-204", url));
        var user = await host.CreateUserAsync("gw204@example.com");

        using var response = await user.Http.DeleteAsync("/api/deploy/deployments/dep-1");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal([AuditTypes.DeployDeleted], await AuditTypesAsync(host));
    }

    [PostgresFact]
    public async Task A_pending_delete_then_a_confirmed_one_are_two_distinct_audit_events()
    {
        var (api, url, _) = await StartFakeDeployApiAsync(n => n == 1 ? Results.Json(new { status = "deleting" }, statusCode: 202) : Results.NoContent());
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith("gw-both", url));
        var user = await host.CreateUserAsync("gwboth@example.com");

        Assert.Equal(HttpStatusCode.Accepted, (await user.Http.DeleteAsync("/api/deploy/deployments/dep-1")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync("/api/deploy/deployments/dep-1")).StatusCode);

        Assert.Equal([AuditTypes.DeployDeletePending, AuditTypes.DeployDeleted], await AuditTypesAsync(host));
    }

    [PostgresFact]
    public async Task A_failed_delete_is_not_audited_at_all()
    {
        var (api, url, _) = await StartFakeDeployApiAsync(_ => Results.Problem("down", statusCode: 503));
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith("gw-fail", url));
        var user = await host.CreateUserAsync("gwfail@example.com");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await user.Http.DeleteAsync("/api/deploy/deployments/dep-1")).StatusCode);

        Assert.Empty(await AuditTypesAsync(host));
    }

    // ---- through the proxy, the CLI's own client code ----------------------------------------------------------------------------------------
    //
    // The CLI authenticates with a bearer token, which the Gateway's deploy proxy does not accept today (it only recognises the cookie session: a real CLI
    // gets 401 - see the Stage 1.3 report). So the CLI's HTTP client class is driven here with a signed-in SESSION, through the real proxy: what the CLI
    // does with the 202 and the 204 it receives is the code under test; how the CLI authenticates is a separate, open decision.

    [PostgresFact]
    public async Task The_cli_client_maps_a_202_through_the_gateway_to_pending_and_a_204_to_deleted()
    {
        var (api, url, calls) = await StartFakeDeployApiAsync(n => n == 1 ? Results.Json(new { deploymentId = "dep-9", status = "deleting" }, statusCode: 202) : Results.NoContent());
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith("gw-cli", url));
        using var user = await host.CreateUserAsync("gwcli@example.com");
        var client = new Awid.Cli.Deploy.DeployApiClient(user.Http);

        var first = await client.DeleteAsync("dep-9", CancellationToken.None);
        var second = await client.DeleteAsync("dep-9", CancellationToken.None);

        Assert.Equal(Awid.Cli.Deploy.DeleteOutcome.Pending, first);                  // 202 through the real proxy is pending, not deleted
        Assert.Equal(Awid.Cli.Deploy.DeleteOutcome.Deleted, second);                 // 204 is the confirmation
        Assert.Equal(["dep-9", "dep-9"], calls);
        Assert.Equal([AuditTypes.DeployDeletePending, AuditTypes.DeployDeleted], await AuditTypesAsync(host));
    }
}
