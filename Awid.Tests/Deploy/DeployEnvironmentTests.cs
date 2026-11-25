using System.Net;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>
/// The environment variables of a deployment are the tenant's secrets. Update semantics (omitted = keep, an object = the complete new set, an empty object = clear) and their protection
/// at rest (ASP.NET Core Data Protection, key ring in a host directory): what is stored is never clear text, nothing is ever stored in clear when protection fails, a stored value
/// that cannot be opened stops the operation that needs it (it never falls back to "no variables"), and values are never returned by the API.
/// </summary>
public sealed class DeployEnvironmentTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private static string Image(char digest) => $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app@sha256:{new string(digest, 64)}";

    private static IEnvironmentProtector Shared => TestEnvironment.Shared;

    private static string Stored(params (string Key, string Value)[] variables) => TestEnvironment.Stored(Shared, variables);

    /// <summary>The body of an update. <paramref name="env"/> null leaves the property OUT of the request (which is the whole point of the tests below).</summary>
    private static object UpdateBody(Dictionary<string, string>? env) => env is null
        ? new { name = "test-app", imageRef = Image('b'), port = 9090, memoryMb = 384, cpuCores = 0.5, diskMb = 1024, healthCheckPath = "/ready" }
        : new { name = "test-app", imageRef = Image('b'), port = 9090, memoryMb = 384, cpuCores = 0.5, diskMb = 1024, healthCheckPath = "/ready", envVars = env };

    private static Task<HttpResponseMessage> PutAsync(DeployApp app, object body, string id = Id) =>
        app.Client.SendAsync(app.Request(HttpMethod.Put, $"/api/deploy/deployments/{id}", body));

    private static Deployment Seed(DeployApp app, string storedEnvironment, string id = Id, string name = "test-app")
    {
        var row = Row(id);
        row.Name = name;
        row.Port = 8080; row.MemoryMb = 256; row.CpuCores = 0.25; row.DiskMb = 512; row.HealthCheckPath = "/health";
        row.EnvVarsJson = storedEnvironment;
        app.Repo.Seed(row);
        return row;
    }

    private static object CreateBody(Dictionary<string, string>? env) => env is null
        ? DeployApp.ValidBody()
        : new { name = "my-app", imageRef = $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app@sha256:{new string('a', 64)}", port = 8080, memoryMb = 256, cpuCores = 0.25, diskMb = 512, healthCheckPath = "/health", envVars = env };

    // ---- creation ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_new_deployment_stores_its_environment_protected_and_starts_the_container_with_the_real_values()
    {
        await using var app = DeployApp.Start();

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", CreateBody(new() { ["API_KEY"] = "s3cret-value-123", ["MODE"] = "prod" })));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var row = Assert.Single(app.Repo.All);
        Assert.StartsWith("dp1:", row.EnvVarsJson);
        Assert.DoesNotContain("s3cret-value-123", row.EnvVarsJson);                            // not in the clear ...
        Assert.DoesNotContain("API_KEY", row.EnvVarsJson);                                     // ... and not even the names
        var start = Assert.Single(app.Runtime.StartCalls);
        Assert.Equal("s3cret-value-123", start.EnvVars["API_KEY"]);                            // the container does get the values
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("s3cret-value-123", text);                                       // the API never returns a value
        Assert.Equal(["API_KEY", "MODE"], JsonDocument.Parse(text).RootElement.GetProperty("envVarNames").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task A_creation_without_environment_variables_stores_an_empty_protected_environment()
    {
        await using var app = DeployApp.Start();

        Assert.Equal(HttpStatusCode.Created, (await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", CreateBody(null)))).StatusCode);

        var row = Assert.Single(app.Repo.All);
        Assert.StartsWith("dp1:", row.EnvVarsJson);
        Assert.Empty(Shared.Unprotect(row.EnvVarsJson));
        Assert.Empty(Assert.Single(app.Runtime.StartCalls).EnvVars);
    }

    [Fact]
    public async Task When_the_environment_cannot_be_protected_nothing_is_created_and_nothing_is_stored_in_the_clear()
    {
        var protector = new FlakyProtector(Shared) { FailProtect = true };
        await using var app = DeployApp.Start(protector: protector);

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", CreateBody(new() { ["API_KEY"] = "s3cret-value-123" })));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("Environment unavailable", text);
        Assert.Contains("Nothing was created", text);
        Assert.DoesNotContain("s3cret-value-123", text);
        Assert.Empty(app.Repo.All);
        Assert.Empty(app.Runtime.StartCalls);
    }

    // ---- update semantics -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_update_that_leaves_the_environment_out_keeps_the_variables_the_deployment_has()
    {
        await using var app = DeployApp.Start();
        var original = Stored(("OLD", "old-secret"), ("KEEP", "kept"));
        var row = Seed(app, original);

        var response = await PutAsync(app, UpdateBody(null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(app.Runtime.ReplaceCalls);
        Assert.Equal(Image('b'), call.ImageRef);                                               // everything else was updated ...
        Assert.Equal(new Dictionary<string, string> { ["OLD"] = "old-secret", ["KEEP"] = "kept" }, call.EnvVars);   // ... and the environment is exactly what it was
        Assert.Equal(original, row.EnvVarsJson);                                               // byte for byte: nothing was re-encrypted or rewritten
        Assert.Null(row.PreviousConfigJson);
        Assert.Equal(["KEEP", "OLD"], JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("envVarNames").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task An_update_that_gives_an_environment_replaces_all_of_it()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app, Stored(("OLD", "old-secret"), ("GONE", "x")));

        var response = await PutAsync(app, UpdateBody(new() { ["NEW"] = "new-secret" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new Dictionary<string, string> { ["NEW"] = "new-secret" }, Assert.Single(app.Runtime.ReplaceCalls).EnvVars);   // OLD and GONE are gone
        Assert.StartsWith("dp1:", row.EnvVarsJson);
        Assert.DoesNotContain("new-secret", row.EnvVarsJson);
        Assert.Equal(new Dictionary<string, string> { ["NEW"] = "new-secret" }, Shared.Unprotect(row.EnvVarsJson));
    }

    [Fact]
    public async Task An_update_with_an_empty_environment_clears_the_variables_and_only_that_does()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app, Stored(("OLD", "old-secret")));

        var response = await PutAsync(app, UpdateBody(new()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(Assert.Single(app.Runtime.ReplaceCalls).EnvVars);
        Assert.Empty(Shared.Unprotect(row.EnvVarsJson));
        Assert.Empty(JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("envVarNames").EnumerateArray());
    }

    [Fact]
    public async Task An_explicit_null_is_the_same_as_leaving_the_environment_out_it_is_never_read_as_clear_them()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app, Stored(("OLD", "old-secret")));
        var body = new { name = "test-app", imageRef = Image('b'), port = 9090, memoryMb = 384, cpuCores = 0.5, diskMb = 1024, healthCheckPath = "/ready", envVars = (Dictionary<string, string>?)null };

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(app, body)).StatusCode);

        Assert.Equal("old-secret", Assert.Single(app.Runtime.ReplaceCalls).EnvVars["OLD"]);
        Assert.Equal("old-secret", Shared.Unprotect(row.EnvVarsJson)["OLD"]);
    }

    [Fact]
    public async Task A_rolled_back_update_puts_the_previous_protected_environment_back_never_clear_text_never_the_new_one()
    {
        await using var app = DeployApp.Start();
        var original = Stored(("OLD", "old-secret"));
        var row = Seed(app, original);
        app.Runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(new RuntimeException("Runtime Manager rejected replace request (BadGateway)", HttpStatusCode.BadGateway, "no") { RolledBack = true });

        var response = await PutAsync(app, UpdateBody(new() { ["NEW"] = "new-secret" }));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(original, row.EnvVarsJson);
        Assert.Null(row.PreviousConfigJson);
        Assert.DoesNotContain("new-secret", row.EnvVarsJson);
    }

    [Fact]
    public async Task An_environment_saved_in_the_clear_before_protection_existed_is_still_used_and_kept_by_an_update_that_leaves_it_out()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app, "{\"MODE\":\"old\"}");                                             // the legacy form

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(app, UpdateBody(null))).StatusCode);
        Assert.Equal("old", Assert.Single(app.Runtime.ReplaceCalls).EnvVars["MODE"]);          // read as before
        Assert.Equal("{\"MODE\":\"old\"}", row.EnvVarsJson);                                   // not touched: the start-up migration is what rewrites it

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(app, UpdateBody(new() { ["MODE"] = "new" }))).StatusCode);
        Assert.StartsWith("dp1:", row.EnvVarsJson);                                            // anything the API writes is protected
    }

    // ---- fail closed ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task When_the_stored_environment_cannot_be_opened_an_update_that_keeps_it_changes_nothing()
    {
        await using var app = DeployApp.Start();
        var lost = TestEnvironment.NewProtector().Protect(new Dictionary<string, string> { ["OLD"] = "old-secret" });   // protected with a key ring this host does not have
        var row = Seed(app, lost);

        var response = await PutAsync(app, UpdateBody(null));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("Environment unavailable", await response.Content.ReadAsStringAsync());
        Assert.Empty(app.Runtime.ReplaceCalls);                                                // the running container is untouched
        Assert.Equal((0, null, lost), (row.Revision, row.UpdateStartedAt, row.EnvVarsJson));
        Assert.Null(row.PreviousConfigJson);
    }

    [Fact]
    public async Task An_update_that_gives_a_new_environment_works_even_when_the_stored_one_cannot_be_opened_which_is_how_a_lost_key_ring_is_recovered_from()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app, TestEnvironment.NewProtector().Protect(new Dictionary<string, string> { ["OLD"] = "old-secret" }));

        var response = await PutAsync(app, UpdateBody(new() { ["NEW"] = "new-secret" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new Dictionary<string, string> { ["NEW"] = "new-secret" }, Assert.Single(app.Runtime.ReplaceCalls).EnvVars);
        Assert.Equal("new-secret", Shared.Unprotect(row.EnvVarsJson)["NEW"]);
    }

    [Fact]
    public async Task When_a_new_environment_cannot_be_protected_the_update_is_refused_before_anything_is_recorded()
    {
        var protector = new FlakyProtector(Shared);
        await using var app = DeployApp.Start(protector: protector);
        var original = Stored(("OLD", "old-secret"));
        var row = Seed(app, original);
        protector.FailProtect = true;

        var response = await PutAsync(app, UpdateBody(new() { ["NEW"] = "new-secret" }));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Equal((0, null, original), (row.Revision, row.UpdateStartedAt, row.EnvVarsJson));
        Assert.DoesNotContain("new-secret", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_stored_environment_that_cannot_be_opened_never_becomes_no_variables_the_container_is_not_started_without_them()
    {
        // The updater opens the environment itself, right before the Runtime Manager is asked: a failure there must end as "nothing changed" and never as a start without variables.
        var protector = new FlakyProtector(Shared);
        await using var app = DeployApp.Start(protector: protector);
        var original = Stored(("OLD", "old-secret"));
        var row = Seed(app, original);
        protector.FailUnprotect = true;

        var response = await PutAsync(app, UpdateBody(new() { ["NEW"] = "new-secret" }));    // protecting works; opening (to start the container) does not

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Null(row.UpdateStartedAt);                                                       // the begin was rolled back ...
        Assert.Null(row.PreviousConfigJson);
        Assert.Equal(original, row.EnvVarsJson);                                                // ... and the previous environment is back, byte for byte
        Assert.Equal(Image('a'), row.ImageRef);
    }

    // ---- what the API reports ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_api_reports_the_names_sorted_and_never_a_value_and_one_unreadable_environment_does_not_break_the_list()
    {
        await using var app = DeployApp.Start();
        Seed(app, Stored(("ZETA", "zeta-secret-value"), ("API_KEY", "api-secret-value")), id: Id, name: "app-one");
        Seed(app, TestEnvironment.NewProtector().Protect(new Dictionary<string, string> { ["LOST"] = "lost-secret-value" }), id: "b1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4", name: "app-two");

        var item = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}"));
        var list = await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/deploy/deployments"));

        Assert.Equal(HttpStatusCode.OK, item.StatusCode);
        var itemText = await item.Content.ReadAsStringAsync();
        Assert.Equal(["API_KEY", "ZETA"], JsonDocument.Parse(itemText).RootElement.GetProperty("envVarNames").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain("zeta-secret-value", itemText);
        Assert.DoesNotContain("api-secret-value", itemText);

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listText = await list.Content.ReadAsStringAsync();
        var elements = JsonDocument.Parse(listText).RootElement.EnumerateArray().ToList();
        Assert.Equal(2, elements.Count);
        var unreadable = elements.Single(e => e.GetProperty("name").GetString() == "app-two");
        Assert.True(!unreadable.TryGetProperty("envVarNames", out var names) || names.ValueKind == JsonValueKind.Null);   // unknown, not "none"
        Assert.DoesNotContain("lost-secret-value", listText);
        Assert.DoesNotContain("zeta-secret-value", listText);
    }
}
