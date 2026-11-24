using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Registry;
using Awid.Gateway.Registry;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>
/// Pins the dashboard to the Gateway: <c>dashboard/src/registry-contract.json</c> holds an example of <c>GET /api/registry</c> for each state, the dashboard tests render exactly
/// those bodies, and this test fetches the REAL endpoint, in the same states, and requires the same SHAPE (keys, nesting and the kind of every value; never the values
/// themselves). If the endpoint changes, this fails until the file is updated, and the dashboard tests then run against the new shape.
/// </summary>
public sealed partial class RegistryApiContractTests
{
    private static string ContractPath([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "dashboard", "src", "registry-contract.json"));

    /// <summary>A body reduced to its shape: object keys (sorted) with the KIND of each value (guid, date, string, number, bool, null).</summary>
    private static JsonNode? Shape(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Shape(p.Value)))),
        JsonArray a => new JsonArray(a.Select(Shape).ToArray()),
        JsonValue v when v.TryGetValue<bool>(out _) => "bool",
        JsonValue v when v.TryGetValue<double>(out _) => "number",
        JsonValue v when v.TryGetValue<string>(out var s) => GuidPattern().IsMatch(s) ? "guid" : DatePattern().IsMatch(s) ? "date" : "string",
        _ => "other",
    };

    private static JsonObject Contract(string state) => JsonNode.Parse(File.ReadAllText(ContractPath()))!.AsObject()[state]!.AsObject();

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}")]
    private static partial Regex DatePattern();

    private static void AssertSameShape(string state, JsonNode? actual) =>
        Assert.Equal(Shape(Contract(state)).ToJsonString(), Shape(actual).ToJsonString());

    [PostgresFact]
    public async Task The_real_status_endpoint_has_exactly_the_shape_the_dashboard_is_built_and_tested_against()
    {
        await using var azure = await FakeAzure.StartAsync();
        var settings = new Dictionary<string, string?>
        {
            ["Gateway:Registry:Enabled"] = "true",
            ["Gateway:Registry:SubscriptionId"] = FakeAzure.Subscription,
            ["Gateway:Registry:ResourceGroup"] = FakeAzure.ResourceGroup,
            ["Gateway:Registry:RegistryName"] = FakeAzure.RegistryName,
            ["Gateway:Registry:LoginServer"] = "awiddeploy.azurecr.io",
            ["Gateway:Registry:ManagedIdentityClientId"] = FakeAzure.ClientId,
        };
        var endpoints = RegistryIssuerHarness.TestEndpoints(azure.BaseUri, azure.BaseUri);
        await using var host = await ControlPlaneHost.StartAsync(settings, configureServices: s =>
        {
            s.AddSingleton(endpoints);
            s.AddSingleton(new RegistryJanitorOptions { Run = false });
        });
        var alice = await host.CreateUserAsync("alice@example.test");
        Guid userId;
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            var user = await db.Users.SingleAsync(u => u.Email == "alice@example.test");
            db.BetaEntitlements.Add(new BetaEntitlement { Id = Guid.NewGuid(), UserId = user.Id, Product = "deploy", GrantedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            userId = user.Id;
        }

        async Task<JsonNode?> GetAsync() => JsonNode.Parse(await (await alice.Http.GetAsync("/api/registry")).Content.ReadAsStringAsync());
        async Task Db(Func<AwidDbContext, Task> action)
        {
            await using var scope = host.Gateway.Services.CreateAsyncScope();
            await action(scope.ServiceProvider.GetRequiredService<AwidDbContext>());
        }

        // idle
        var idle = await GetAsync();
        AssertSameShape("idle", idle);
        Assert.Equal(userId.ToString("D"), idle!["namespace"]!.GetValue<string>());
        Assert.Equal("beta", idle["access"]!.GetValue<string>());

        // pending: a row exists, the Azure calls are in flight
        await Db(async db => await new RegistryCredentialStore(db).OpenAsync(userId, DateTimeOffset.UtcNow, new RegistryIssuanceLimits(6, 60), default));
        var pending = await GetAsync();
        AssertSameShape("pending", pending);
        Assert.Equal("pending", pending!["activeCredential"]!["state"]!.GetValue<string>());
        await Db(db => db.RegistryCredentials.ExecuteDeleteAsync());

        // active: issued through the real endpoint
        Assert.Equal(System.Net.HttpStatusCode.Created, (await alice.Http.PostAsync("/api/registry/credentials", null)).StatusCode);
        var active = await GetAsync();
        AssertSameShape("active", active);
        Assert.Equal("active", active!["activeCredential"]!["state"]!.GetValue<string>());
        Assert.DoesNotContain(azure.Password, active.ToJsonString());   // and never a password, in any state

        // paused
        await alice.Http.DeleteAsync("/api/registry/credentials/current");
        await Db(async db => await new RegistryCredentialStore(db).SetPausedAsync(true, "drill", DateTimeOffset.UtcNow, default));
        var paused = await GetAsync();
        AssertSameShape("paused", paused);
        Assert.True(paused!["paused"]!.GetValue<bool>());
    }

    [Fact]
    public void The_contract_file_covers_every_state_the_dashboard_renders_and_holds_no_secret_field()
    {
        var all = JsonNode.Parse(File.ReadAllText(ContractPath()))!.AsObject();
        all.Remove("_comment");

        foreach (var state in new[] { "idle", "active", "pending", "paused" }) Assert.True(all.ContainsKey(state), state);
        Assert.DoesNotMatch("(?i)password|secret", all.ToJsonString());
    }
}
