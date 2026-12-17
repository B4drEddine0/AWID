using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Deploy;

/// <summary>Moving a deployment to another subdomain, over HTTP and against the real PostgreSQL stores; only the Runtime Manager is faked.</summary>
public sealed class DeploymentAddressPostgresTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4", OtherId = "b1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private static readonly Guid OtherUser = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private sealed class Fixture(PostgresTestDatabase db, DeployApp app) : IAsyncDisposable
    {
        public DeployApp App => app;
        public static async Task<Fixture> StartAsync()
        {
            var database = await PostgresTestDatabase.CreateAsync();
            await using (var db = PostgresDeployDatabase.Open(database.ConnectionString))
            {
                await db.Database.MigrateAsync();
                var mine = DeployTestData.Row(Id); mine.EnvVarsJson = TestEnvironment.Stored(TestEnvironment.Shared, ("A", "1"));
                var other = DeployTestData.Row(OtherId, user: OtherUser); other.Name = "taken"; other.PublicUrl = "https://taken.awid.tech";
                db.Deployments.AddRange(mine, other);
                await db.SaveChangesAsync();
            }
            return new(database, DeployApp.Start(database: database.ConnectionString));
        }

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, Guid? user = null) =>
            await App.Client.SendAsync(App.Request(method, "/api/deploy" + path, body, user));

        public Task<HttpResponseMessage> MoveAsync(string to, string id = Id, Guid? user = null) => SendAsync(HttpMethod.Put, $"/deployments/{id}/address", new { subdomain = to }, user);

        public async Task<JsonElement> JsonAsync(HttpMethod method, string path) => await (await SendAsync(method, path)).Content.ReadFromJsonAsync<JsonElement>();

        public async Task<Deployment> RowAsync(string id = Id)
        {
            await using var open = PostgresDeployDatabase.Open(db.ConnectionString);
            return await open.Deployments.AsNoTracking().SingleAsync(d => d.DeploymentId == id);
        }

        public async ValueTask DisposeAsync() { await App.DisposeAsync(); await db.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task A_move_is_served_at_both_addresses_and_touches_nothing_but_the_address()
    {
        await using var f = await Fixture.StartAsync();
        var before = await f.RowAsync();

        var response = await f.MoveAsync("  New-Home ");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var view = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("new-home", view.GetProperty("subdomain").GetString());
        Assert.Equal("https://new-home.awid.tech", view.GetProperty("publicUrl").GetString());
        Assert.Equal("https://test-app.awid.tech", view.GetProperty("previousUrl").GetString());

        Assert.Equal(["new-home", "test-app"], Assert.Single(f.App.Runtime.SubdomainCalls).Subdomains);   // both served: nothing is unreachable
        Assert.Empty(f.App.Runtime.ReplaceCalls);      // no restart
        Assert.Empty(f.App.Runtime.StartCalls);        // no new container
        Assert.Empty(f.App.Runtime.StopCalls);
        Assert.Empty(f.App.Builder.Started);           // no image build

        var after = await f.RowAsync();
        Assert.Equal((before.ImageRef, before.EnvVarsJson, before.Status, before.Revision, before.Name), (after.ImageRef, after.EnvVarsJson, after.Status, after.Revision, after.Name));
        var listed = await f.JsonAsync(HttpMethod.Get, $"/deployments/{Id}");
        Assert.Equal("https://new-home.awid.tech", listed.GetProperty("publicUrl").GetString());
        Assert.Contains(f.App.Events.All, e => e.Type == DeploymentEventTypes.AddressChanged);
    }

    [PostgresFact]
    public async Task An_address_somebody_else_holds_is_refused_whether_it_is_their_name_their_new_one_or_their_old_one()
    {
        await using var f = await Fixture.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await f.MoveAsync("their-new", OtherId, OtherUser)).StatusCode);
        f.App.Runtime.SubdomainCalls.Clear();

        foreach (var held in new[] { "taken", "their-new" })
        {
            Assert.False((await f.JsonAsync(HttpMethod.Get, $"/subdomains/{held}?deployment={Id}")).GetProperty("available").GetBoolean());
            Assert.Equal(HttpStatusCode.Conflict, (await f.MoveAsync(held)).StatusCode);
        }
        Assert.Empty(f.App.Runtime.SubdomainCalls);
        Assert.Equal("https://test-app.awid.tech", (await f.RowAsync()).PublicUrl);

        // A new deployment cannot take them either.
        var create = await f.SendAsync(HttpMethod.Post, "/deployments", DeployApp.ValidBody("their-new"));
        Assert.Equal(HttpStatusCode.Conflict, create.StatusCode);
    }

    [PostgresFact]
    public async Task Two_deployments_asking_for_one_address_at_the_same_moment_get_it_once()
    {
        await using var f = await Fixture.StartAsync();
        var results = await Task.WhenAll(f.MoveAsync("popular"), f.MoveAsync("popular", OtherId, OtherUser));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], results.Select(r => r.StatusCode).Order());
        Assert.Single(new[] { await f.RowAsync(), await f.RowAsync(OtherId) }, d => d.Subdomain == "popular");
    }

    [PostgresTheory]
    [InlineData("ab")]
    [InlineData("has_underscore")]
    [InlineData("-dash")]
    [InlineData("www")]
    [InlineData("a.b")]
    [InlineData("")]
    public async Task A_name_that_is_not_allowed_is_refused_before_anything_changes(string name)
    {
        await using var f = await Fixture.StartAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await f.MoveAsync(name)).StatusCode);
        if (name.Length > 0) Assert.False((await f.JsonAsync(HttpMethod.Get, $"/subdomains/{name}")).GetProperty("available").GetBoolean());
        Assert.Empty(f.App.Runtime.SubdomainCalls);
    }

    [PostgresFact]
    public async Task Nobody_can_see_or_move_somebody_elses_deployment()
    {
        await using var f = await Fixture.StartAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await f.MoveAsync("mine-now", OtherId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.SendAsync(HttpMethod.Get, $"/deployments/{OtherId}/address")).StatusCode);
    }

    [PostgresFact]
    public async Task A_runtime_that_refuses_leaves_the_deployment_where_it_was()
    {
        await using var f = await Fixture.StartAsync();
        f.App.Runtime.SubdomainsBehavior = (_, names) => names[0] == "new-home" ? throw new RuntimeException("caddy said no") : Task.FromResult(true);
        var response = await f.MoveAsync("new-home");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("still at https://test-app.awid.tech", text);
        Assert.DoesNotContain("caddy", text);
        var row = await f.RowAsync();
        Assert.Null(row.Subdomain);
        Assert.Equal("https://test-app.awid.tech", row.PublicUrl);
        Assert.Equal(["test-app"], f.App.Runtime.SubdomainCalls[^1].Subdomains);
        // and the address it did not get is free again
        Assert.True((await f.JsonAsync(HttpMethod.Get, "/subdomains/new-home")).GetProperty("available").GetBoolean());
    }

    [PostgresFact]
    public async Task The_old_address_is_given_up_after_the_transition_but_the_name_stays_its_owners()
    {
        await using var f = await Fixture.StartAsync();
        await f.MoveAsync("second");
        await f.MoveAsync("third");                                     // the previous one is now "second"
        Assert.Equal(["third", "second"], f.App.Runtime.SubdomainCalls[^1].Subdomains);

        f.App.Clock.Advance(f.App.Options.AddressTransition + TimeSpan.FromMinutes(1));
        await using (var scope = f.App.App.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AddressService>().SyncAsync(await f.RowAsync(), running: true, default);

        Assert.Equal(["third"], f.App.Runtime.SubdomainCalls[^1].Subdomains);
        Assert.Null((await f.RowAsync()).PreviousSubdomain);
        Assert.Equal(HttpStatusCode.OK, (await f.MoveAsync("second", OtherId, OtherUser)).StatusCode);        // free for anybody
        Assert.Equal(HttpStatusCode.Conflict, (await f.MoveAsync("test-app", OtherId, OtherUser)).StatusCode); // where it was first served: never somebody else's app
        Assert.Equal(HttpStatusCode.OK, (await f.MoveAsync("test-app")).StatusCode);                            // its owner can go back
    }

    [PostgresFact]
    public async Task A_restart_after_a_move_stays_at_the_new_address()
    {
        await using var f = await Fixture.StartAsync();
        await f.MoveAsync("new-home");
        Assert.Equal(HttpStatusCode.OK, (await f.SendAsync(HttpMethod.Post, $"/deployments/{Id}/restart")).StatusCode);
        Assert.Null(Assert.Single(f.App.Runtime.ReplaceCalls).Subdomains);   // the Runtime Manager keeps the ones it has
        Assert.Equal("https://new-home.awid.tech", (await f.RowAsync()).PublicUrl);
    }
}
