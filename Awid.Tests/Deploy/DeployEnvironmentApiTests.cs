using System.Net;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>
/// <c>GET</c>/<c>POST /api/deploy/deployments/{id}/env</c>: the names and plain values of a deployment's environment, and ONE atomic, health-checked change per save. The values of secret variables are
/// never returned by anything; a change is a single update (one replacement of the container, one revision) whatever the number of variables in it; and every refusal changes nothing.
/// </summary>
public sealed class DeployEnvironmentApiTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private const string SecretValue = "s3cr3t-value-DO-NOT-LEAK-9f2";
    private static readonly Guid Other = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static Deployment Seed(DeployApp app, string? meta = null, params (string Key, string Value)[] variables)
    {
        var row = Row(Id);
        row.Port = 8080; row.MemoryMb = 256; row.CpuCores = 0.25; row.DiskMb = 512; row.HealthCheckPath = "/health";
        row.EnvVarsJson = TestEnvironment.Stored(TestEnvironment.Shared, variables.Length == 0 ? [("TOKEN", SecretValue), ("LOG_LEVEL", "info")] : variables);
        row.EnvMetaJson = meta ?? EnvironmentMeta.Serialize(["LOG_LEVEL"]);
        app.Repo.Seed(row);
        return row;
    }

    private static Task<HttpResponseMessage> GetAsync(DeployApp app, Guid? user = null, string id = Id) =>
        app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{id}/env", user: user));

    private static Task<HttpResponseMessage> PostAsync(DeployApp app, object body, Guid? user = null, string id = Id) =>
        app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{id}/env", body, user));

    private static Dictionary<string, string> Stored(Deployment row) => TestEnvironment.Shared.Unprotect(row.EnvVarsJson);

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static StartResponse Applied(StartRequest r) => new()
    {
        DeploymentId = r.DeploymentId, ContainerId = "n1", PublicUrl = $"https://{r.DeploymentName}.awid.tech",
        AppliedMemoryMb = r.MemoryMb, AppliedCpuCores = r.CpuCores, AppliedDiskMb = r.DiskMb, AppliedPidsLimit = r.PidsLimit,
    };

    // ---- reading ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Reading_shows_names_the_flags_and_the_values_of_plain_variables_only()
    {
        await using var app = DeployApp.Start();
        Seed(app);

        var response = await GetAsync(app);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(SecretValue, text);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var json = JsonDocument.Parse(text).RootElement;
        var variables = json.GetProperty("variables").EnumerateArray().ToList();
        Assert.Equal(["LOG_LEVEL", "TOKEN"], variables.Select(v => v.GetProperty("name").GetString()));
        Assert.Equal((false, "info"), (variables[0].GetProperty("secret").GetBoolean(), variables[0].GetProperty("value").GetString()));
        Assert.Equal(true, variables[1].GetProperty("secret").GetBoolean());
        Assert.Equal(JsonValueKind.Null, variables[1].GetProperty("value").ValueKind);
        Assert.Equal(128, json.GetProperty("max").GetInt32());
    }

    [Fact]
    public async Task A_deployment_that_predates_the_metadata_has_only_secret_variables()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        row.EnvMetaJson = null;

        var text = await (await GetAsync(app)).Content.ReadAsStringAsync();

        Assert.DoesNotContain("\"info\"", text);
        Assert.DoesNotContain(SecretValue, text);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"plain\": 7}")]
    [InlineData("{\"plain\": [1, 2]}")]
    [InlineData("[\"LOG_LEVEL\"]")]
    [InlineData("")]
    public async Task Damaged_metadata_means_everything_is_secret_never_everything_visible(string meta)
    {
        await using var app = DeployApp.Start();
        Seed(app, meta);

        var text = await (await GetAsync(app)).Content.ReadAsStringAsync();

        Assert.DoesNotContain("\"info\"", text);
        Assert.DoesNotContain(SecretValue, text);
    }

    [Fact]
    public async Task Somebody_elses_deployment_a_deleted_one_and_a_missing_one_are_all_not_found()
    {
        await using var app = DeployApp.Start();
        var mine = Seed(app);
        var deleted = Row("b1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4"); deleted.StoppedAt = DateTimeOffset.UtcNow; deleted.EnvVarsJson = mine.EnvVarsJson;
        app.Repo.Seed(deleted);

        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(app, Other)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(app, null, deleted.DeploymentId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(app, null, "ffffffffffffffffffffffffffffffff")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(app, new { set = new[] { new { name = "X", value = "1" } } }, Other)).StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
    }

    [Fact]
    public async Task The_caller_must_be_identified_and_for_a_change_must_have_a_verified_email()
    {
        await using var app = DeployApp.Start();
        Seed(app);

        var anonymous = new HttpRequestMessage(HttpMethod.Get, $"/api/deploy/deployments/{Id}/env");
        var unverified = app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/env", new { set = new[] { new { name = "X", value = "1" } } });
        unverified.Headers.Remove("X-Awid-Email-Verified"); unverified.Headers.Add("X-Awid-Email-Verified", "false");

        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Client.SendAsync(anonymous)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Client.SendAsync(unverified)).StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
    }

    [Fact]
    public async Task Reading_fails_closed_when_the_environment_cannot_be_opened_and_says_nothing_about_it()
    {
        var protector = new FlakyProtector(TestEnvironment.Shared) { FailUnprotect = true };
        await using var app = DeployApp.Start(protector: protector);
        Seed(app);

        var response = await GetAsync(app);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain("TOKEN", text);
        Assert.DoesNotContain(SecretValue, text);
    }

    // ---- one change = one update ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Several_changes_in_one_save_are_ONE_update_with_ONE_replacement_of_the_container()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var revisionBefore = row.Revision;

        var response = await PostAsync(app, new
        {
            set = new object[] { new { name = "DATABASE_URL", value = "postgres://u:p@h/db" }, new { name = "FEATURE_X", value = "on", secret = false }, new { name = "TOKEN", value = "rotated" } },
            remove = new[] { "LOG_LEVEL" },
        });
        var json = await JsonOf(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(app.Runtime.ReplaceCalls);                                   // one restart for the whole save
        Assert.Equal(revisionBefore + 1, row.Revision);
        Assert.Null(row.UpdateStartedAt);                                          // finished
        Assert.NotNull(row.UpdatedAt);
        Assert.True(json.GetProperty("changed").GetBoolean());
        Assert.Equal(["DATABASE_URL", "FEATURE_X"], json.GetProperty("added").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["TOKEN"], json.GetProperty("updated").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["LOG_LEVEL"], json.GetProperty("removed").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(new Dictionary<string, string> { ["DATABASE_URL"] = "postgres://u:p@h/db", ["FEATURE_X"] = "on", ["TOKEN"] = "rotated" }, app.Runtime.ReplaceCalls[0].EnvVars.ToDictionary(kv => kv.Key, kv => kv.Value));
        Assert.Equal(Stored(row), app.Runtime.ReplaceCalls[0].EnvVars.ToDictionary(kv => kv.Key, kv => kv.Value));
        Assert.Equal(["FEATURE_X"], EnvironmentMeta.PlainNames(row.EnvMetaJson).Order());
    }

    [Fact]
    public async Task Nothing_but_the_environment_changes_and_the_new_container_gets_the_deployments_own_configuration()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        row.Port = 3000; row.MemoryMb = 384; row.HealthCheckPath = "/ready"; var image = row.ImageRef;

        await PostAsync(app, new { set = new[] { new { name = "NEW", value = "1" } } });

        var call = app.Runtime.ReplaceCalls.Single();
        Assert.Equal((image, 3000, 384, "/ready"), (call.ImageRef, call.Port, call.MemoryMb, call.HealthCheckPath));
        Assert.Equal(image, row.ImageRef);
    }

    [Fact]
    public async Task New_variables_are_secret_unless_the_caller_says_otherwise_and_existing_ones_keep_their_flag()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        await PostAsync(app, new { set = new object[] { new { name = "BRAND_NEW", value = "x" }, new { name = "LOG_LEVEL", value = "debug" } } });

        Assert.Equal(["LOG_LEVEL"], EnvironmentMeta.PlainNames(row.EnvMetaJson));   // LOG_LEVEL stayed plain, BRAND_NEW is secret
        var text = await (await GetAsync(app)).Content.ReadAsStringAsync();
        Assert.Contains("\"debug\"", text);
        Assert.DoesNotContain("\"x\"", text);
    }

    [Fact]
    public async Task A_plain_variable_can_become_secret_without_giving_its_value_again_and_the_value_is_kept()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        var response = await PostAsync(app, new { set = new[] { new { name = "LOG_LEVEL", secret = true } } });
        var json = await JsonOf(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["LOG_LEVEL"], json.GetProperty("nowSecret").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("info", Stored(row)["LOG_LEVEL"]);
        Assert.Empty(EnvironmentMeta.PlainNames(row.EnvMetaJson));
        Assert.DoesNotContain("\"info\"", await (await GetAsync(app)).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_secret_becomes_visible_only_when_its_value_is_given_again_never_by_flipping_the_flag()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);

        var flip = await PostAsync(app, new { set = new[] { new { name = "TOKEN", secret = false } } });
        var text = await flip.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, flip.StatusCode);
        Assert.DoesNotContain(SecretValue, text);
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Equal(["LOG_LEVEL"], EnvironmentMeta.PlainNames(row.EnvMetaJson));

        var withValue = await PostAsync(app, new { set = new[] { new { name = "TOKEN", value = "now-public", secret = false } } });

        Assert.Equal(HttpStatusCode.OK, withValue.StatusCode);
        Assert.Contains("\"now-public\"", await (await GetAsync(app)).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_change_that_changes_nothing_does_not_restart_the_deployment()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var before = (row.EnvVarsJson, row.EnvMetaJson, row.Revision);

        var same = await PostAsync(app, new { set = new object[] { new { name = "TOKEN", value = SecretValue }, new { name = "LOG_LEVEL", value = "info", secret = false } } });
        var gone = await PostAsync(app, new { remove = new[] { "NOT_THERE" } });

        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        Assert.False((await JsonOf(same)).GetProperty("changed").GetBoolean());
        Assert.Equal(["NOT_THERE"], (await JsonOf(gone)).GetProperty("notFound").EnumerateArray().Select(e => e.GetString()));
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Equal(before, (row.EnvVarsJson, row.EnvMetaJson, row.Revision));   // not even re-encrypted
    }

    [Fact]
    public async Task Removing_the_last_variable_leaves_an_empty_environment()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app, null, ("ONLY", "1"));

        var response = await PostAsync(app, new { remove = new[] { "ONLY" } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(Stored(row));
        Assert.Null(row.EnvMetaJson);
        Assert.Empty(app.Runtime.ReplaceCalls.Single().EnvVars);
    }

    // ---- refusals change nothing ----------------------------------------------------------------------------------------------------------------

    public static IEnumerable<object[]> BadRequests()
    {
        yield return ["empty", new { }];
        yield return ["empty lists", new { set = Array.Empty<object>(), remove = Array.Empty<string>() }];
        yield return ["bad name", new { set = new[] { new { name = "1BAD", value = "x" } } }];
        yield return ["name with dash", new { set = new[] { new { name = "A-B", value = "x" } } }];
        yield return ["empty name", new { set = new[] { new { name = "", value = "x" } } }];
        yield return ["duplicate", new { set = new[] { new { name = "A", value = "1" }, new { name = "A", value = "2" } } }];
        yield return ["set and remove", new { set = new[] { new { name = "A", value = "1" } }, remove = new[] { "A" } }];
        yield return ["nul", new { set = new[] { new { name = "A", value = "a\0b" } } }];
        yield return ["too long", new { set = new[] { new { name = "A", value = new string('x', EnvironmentApi.MaxValueLength + 1) } } }];
        yield return ["bad remove", new { remove = new[] { "no spaces allowed" } }];
        yield return ["new without value", new { set = new[] { new { name = "BRAND_NEW", secret = true } } }];
    }

    [Theory]
    [MemberData(nameof(BadRequests))]
    public async Task A_request_that_cannot_be_applied_is_refused_whole_and_changes_nothing(string why, object body)
    {
        _ = why;
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var before = (row.EnvVarsJson, row.EnvMetaJson, row.Revision, row.Status);

        var response = await PostAsync(app, body);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Equal(before, (row.EnvVarsJson, row.EnvMetaJson, row.Revision, row.Status));
        Assert.DoesNotContain(SecretValue, text);
        Assert.DoesNotContain("a\0b", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"x\"", text, StringComparison.Ordinal);   // no submitted value is echoed back
    }

    [Fact]
    public async Task More_than_128_variables_or_a_huge_environment_is_refused()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app, null, Enumerable.Range(0, 120).Select(i => ($"V{i}", "1")).ToArray());

        var tooMany = await PostAsync(app, new { set = Enumerable.Range(0, 20).Select(i => new { name = $"NEW{i}", value = "1" }).ToArray() });
        var tooBig = await PostAsync(app, new { set = Enumerable.Range(0, 20).Select(i => new { name = $"BIG{i}", value = new string('x', EnvironmentApi.MaxValueLength) }).ToArray() });

        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooBig.StatusCode);
        Assert.Equal(120, Stored(row).Count);
        Assert.Empty(app.Runtime.ReplaceCalls);
    }

    [Fact]
    public async Task A_refused_runtime_or_an_unavailable_one_changes_nothing()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var before = (row.EnvVarsJson, row.EnvMetaJson, row.Revision);
        app.Runtime.Available = false;

        var response = await PostAsync(app, new { set = new[] { new { name = "NEW", value = "1" } } });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(before, (row.EnvVarsJson, row.EnvMetaJson, row.Revision));
        Assert.Empty(app.Runtime.ReplaceCalls);
    }

    [Fact]
    public async Task A_key_ring_that_cannot_protect_stores_nothing_and_never_stores_in_the_clear()
    {
        var protector = new FlakyProtector(TestEnvironment.Shared);
        await using var app = DeployApp.Start(protector: protector);
        var row = Seed(app);
        var before = (row.EnvVarsJson, row.EnvMetaJson, row.Revision);
        protector.FailProtect = true;

        var response = await PostAsync(app, new { set = new[] { new { name = "NEW", value = "plain-text-must-not-be-stored" } } });
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain("plain-text-must-not-be-stored", text);
        Assert.Equal(before, (row.EnvVarsJson, row.EnvMetaJson, row.Revision));
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.DoesNotContain("plain-text-must-not-be-stored", row.EnvVarsJson);
    }

    // ---- failure: the previous container AND the previous environment come back --------------------------------------------------------------------------

    [Fact]
    public async Task When_the_new_version_does_not_become_healthy_the_previous_environment_and_flags_are_restored()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var before = (row.EnvVarsJson, row.EnvMetaJson);
        var calls = 0;
        app.Runtime.ReplaceBehavior = (r, _) => ++calls == 1
            ? throw new RuntimeException("Runtime Manager rejected replace request (BadGateway)", HttpStatusCode.BadGateway, "the new version never became healthy") { RolledBack = true }
            : Task.FromResult(Applied(r));

        var response = await PostAsync(app, new { set = new[] { new { name = "BREAKS_THE_APP", value = "yes", secret = false } }, remove = new[] { "TOKEN" } });
        var text = await response.Content.ReadAsStringAsync();

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("previous version was restored", text);
        Assert.Equal(before, (row.EnvVarsJson, row.EnvMetaJson));                    // byte for byte: the old ciphertext, the old flags
        Assert.Equal(SecretValue, Stored(row)["TOKEN"]);
        Assert.Null(row.UpdateStartedAt);
        Assert.DoesNotContain(SecretValue, text);
        Assert.DoesNotContain("BREAKS_THE_APP", text);
    }

    [Fact]
    public async Task Two_saves_never_overwrite_each_other_the_second_one_is_told_to_read_again()
    {
        var protector = new FlakyProtector(TestEnvironment.Shared);
        await using var app = DeployApp.Start(protector: protector);
        var row = Seed(app);
        // Another save finishes between this one reading the environment and beginning its update.
        protector.OnProtect = () =>
        {
            protector.OnProtect = null;
            row.EnvVarsJson = TestEnvironment.Stored(TestEnvironment.Shared, ("TOKEN", SecretValue), ("LOG_LEVEL", "info"), ("FROM_THE_OTHER_SAVE", "1"));
        };

        var response = await PostAsync(app, new { set = new[] { new { name = "MINE", value = "1" } } });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("Read it again", await response.Content.ReadAsStringAsync());
        Assert.Empty(app.Runtime.ReplaceCalls);
        Assert.Contains("FROM_THE_OTHER_SAVE", Stored(row).Keys);                    // the other save survived
        Assert.DoesNotContain("MINE", Stored(row).Keys);
    }

    [Fact]
    public async Task A_save_during_an_update_or_a_restart_is_refused_not_queued()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        row.UpdateStartedAt = DateTimeOffset.UtcNow;

        var response = await PostAsync(app, new { set = new[] { new { name = "NEW", value = "1" } } });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(app.Runtime.ReplaceCalls);
    }

    // ---- the rest of the update machinery keeps the flags straight ----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_restart_and_an_update_without_an_environment_keep_the_environment_and_its_flags()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        var before = (row.EnvVarsJson, row.EnvMetaJson);

        var restart = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/restart"));
        var update = await app.Client.SendAsync(app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}", ValidBody()));

        Assert.Equal(HttpStatusCode.OK, restart.StatusCode);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal(before, (row.EnvVarsJson, row.EnvMetaJson));
    }

    [Fact]
    public async Task Replacing_the_whole_environment_through_an_update_makes_every_variable_secret_again()
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        Assert.Equal(["LOG_LEVEL"], EnvironmentMeta.PlainNames(row.EnvMetaJson));

        var body = new
        {
            name = "test-app", imageRef = $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app@sha256:{new string('b', 64)}", port = 8080, memoryMb = 256, cpuCores = 0.25, diskMb = 512,
            healthCheckPath = "/health", envVars = new Dictionary<string, string> { ["LOG_LEVEL"] = "debug" },
        };
        var update = await app.Client.SendAsync(app.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}", body));

        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Null(row.EnvMetaJson);
        Assert.DoesNotContain("\"debug\"", await (await GetAsync(app)).Content.ReadAsStringAsync());
    }

    private static object ValidBody() => new
    {
        name = "test-app", imageRef = $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/app@sha256:{new string('c', 64)}", port = 8080, memoryMb = 256, cpuCores = 0.25, diskMb = 512, healthCheckPath = "/health",
    };

    // ---- the registry answer used by `awid deploy init` ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_registry_answer_names_the_host_and_the_callers_own_namespace_only()
    {
        await using var app = DeployApp.Start();

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/deploy/registry"));
        var json = await JsonOf(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(DeployApp.AcrHost, json.GetProperty("registry").GetString());
        Assert.Equal(DeployApp.UserId.ToString("D"), json.GetProperty("userId").GetString());
        Assert.Equal($"{DeployApp.AcrHost}/{DeployApp.UserId:D}", json.GetProperty("imagePrefix").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/deploy/registry"))).StatusCode);
    }

    [Fact]
    public async Task The_registry_answer_is_not_found_when_no_registry_is_configured()
    {
        await using var app = DeployApp.Start(o => o.AcrHostname = "");

        Assert.Equal(HttpStatusCode.NotFound, (await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/deploy/registry"))).StatusCode);
    }

    // ---- the metadata itself ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Metadata_round_trips_sorted_and_without_duplicates_and_is_null_when_empty()
    {
        Assert.Null(EnvironmentMeta.Serialize([]));
        Assert.Equal("{\"plain\":[\"A\",\"B\"]}", EnvironmentMeta.Serialize(["B", "A", "B"]));
        Assert.Equal(["A", "B"], EnvironmentMeta.PlainNames("{\"plain\":[\"A\",\"B\"]}").Order());
    }
}
