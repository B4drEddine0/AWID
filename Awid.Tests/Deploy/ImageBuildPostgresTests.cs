using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Awid.Tests.Deploy;

/// <summary>Build variables: a change builds a new image and deploys it, over HTTP and against the real stores. The builder, the Runtime Manager and the Core are fakes.</summary>
public sealed class ImageBuildPostgresTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private static string Image => DeployTestData.Row(Id).ImageRef;
    private static string Built => $"{DeployApp.AcrHost}/{DeployApp.UserId:D}/test-app@{FakeImageBuilder.Digest}";

    private sealed class Fixture(PostgresTestDatabase database, DeployApp app) : IAsyncDisposable
    {
        public DeployApp App => app;
        public static async Task<Fixture> StartAsync(bool withSource = true, Dictionary<string, string>? args = null, string[]? secrets = null)
        {
            var db = await PostgresTestDatabase.CreateAsync();
            await using (var open = PostgresDeployDatabase.Open(db.ConnectionString))
            {
                await open.Database.MigrateAsync();
                var row = DeployTestData.Row(Id);
                row.EnvVarsJson = TestEnvironment.Stored(TestEnvironment.Shared, ("RUNTIME", "kept"));
                open.Deployments.Add(row);
                await open.SaveChangesAsync();
            }
            var f = new Fixture(db, DeployApp.Start(database: db.ConnectionString));
            if (withSource) Assert.Equal(HttpStatusCode.OK, (await SourceArchives.PutAsync(f.App, Id, SourceArchives.Make(Image, args, secrets))).StatusCode);
            return f;
        }

        public async Task<(HttpStatusCode Status, JsonElement Body, string Text)> SendAsync(HttpMethod method, string path, object? body = null, Guid? user = null)
        {
            var response = await App.Client.SendAsync(App.Request(method, $"/api/deploy/deployments/{Id}{path}", body, user));
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length > 0 && text[0] is '{' ? JsonDocument.Parse(text).RootElement : default, text);
        }

        public Task<(HttpStatusCode Status, JsonElement Body, string Text)> SetAsync(string name, string value, bool secret = false) =>
            SendAsync(HttpMethod.Post, "/build-variables", new { set = new[] { new { name, value, secret } } });

        public async Task<JsonElement> ViewAsync() => (await SendAsync(HttpMethod.Get, "/build-variables")).Body;

        public async Task<bool> WorkAsync()
        {
            var worker = new BuildWorker(App.App.Services.GetRequiredService<IServiceScopeFactory>(), new BuildSignal(), App.Clock, NullLogger<BuildWorker>.Instance) { PollInterval = TimeSpan.FromMilliseconds(5) };
            await using var scope = App.App.Services.CreateAsyncScope();
            return await worker.RunNextAsync(scope.ServiceProvider, default);
        }

        public async Task<Deployment> RowAsync()
        {
            await using var open = PostgresDeployDatabase.Open(database.ConnectionString);
            return await open.Deployments.AsNoTracking().SingleAsync(d => d.DeploymentId == Id);
        }

        public async Task<string> EverythingStoredAsync()
        {
            await using var open = PostgresDeployDatabase.Open(database.ConnectionString);
            return JsonSerializer.Serialize(new { d = await open.Deployments.ToListAsync(), b = await open.ImageBuilds.ToListAsync(), s = await open.SavedSources.ToListAsync(), e = App.Events.All });
        }

        public async ValueTask DisposeAsync() { await App.DisposeAsync(); await database.DisposeAsync(); }
    }

    private static string StatusOf(JsonElement view) => view.GetProperty("builds")[0].GetProperty("status").GetString()!;

    [PostgresFact]
    public async Task A_change_builds_a_new_image_with_it_and_deploys_that_image()
    {
        await using var f = await Fixture.StartAsync(args: new() { ["NEXT_PUBLIC_API"] = "https://old", ["COMMON"] = "from-push" });
        var change = await f.SetAsync("NEXT_PUBLIC_API", "https://new");
        Assert.Equal(HttpStatusCode.OK, change.Status);
        Assert.NotNull(change.Body.GetProperty("buildId").GetString());
        Assert.Empty(f.App.Runtime.ReplaceCalls);                    // a build-time change is never a restart of the old image
        var waiting = await f.ViewAsync();
        Assert.Equal("queued", StatusOf(waiting));
        Assert.True(waiting.GetProperty("pending").GetBoolean());

        Assert.True(await f.WorkAsync());

        var spec = Assert.Single(f.App.Builder.Started).Spec;
        Assert.Equal("https://new", spec.Args["NEXT_PUBLIC_API"]);   // the dashboard wins over what the push recorded
        Assert.Equal("from-push", spec.Args["COMMON"]);              // what only the push knew is kept
        Assert.StartsWith($"{DeployApp.AcrHost}/{DeployApp.UserId:D}/test-app:", spec.Destination);
        var replaced = Assert.Single(f.App.Runtime.ReplaceCalls);
        Assert.Equal(Built, replaced.ImageRef);
        Assert.Equal("kept", replaced.EnvVars!["RUNTIME"]);
        Assert.False(replaced.EnvVars.ContainsKey("NEXT_PUBLIC_API")); // never given to the running app

        var row = await f.RowAsync();
        Assert.Equal(Built, row.ImageRef);
        Assert.False(row.BuildEnvPending);
        Assert.Equal(f.App.PushCredentials.Issued, f.App.PushCredentials.Revoked.Count);
        var view = await f.ViewAsync();
        Assert.Equal("succeeded", StatusOf(view));
        Assert.Equal("ready", view.GetProperty("automatic").GetProperty("state").GetString());   // the source now belongs to the new image: the next change builds too
        Assert.NotNull((await f.SetAsync("NEXT_PUBLIC_API", "https://newer")).Body.GetProperty("buildId").GetString());
    }

    [PostgresFact]
    public async Task A_secret_is_a_build_secret_and_its_value_appears_nowhere()
    {
        const string value = "npm_verysecret_0123456789";
        await using var f = await Fixture.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await f.SetAsync("NPM_TOKEN", value, secret: true)).Status);
        f.App.Builder.Status = id => new(id, BuildState.Succeeded, FakeImageBuilder.Digest, null, "ok\n");
        await f.WorkAsync();

        var spec = Assert.Single(f.App.Builder.Started).Spec;
        Assert.Equal(value, spec.Secrets["NPM_TOKEN"]);
        Assert.False(spec.Args.ContainsKey("NPM_TOKEN"));            // an argument would be in the image's history
        Assert.DoesNotContain(value, spec.ToString());
        var view = await f.SendAsync(HttpMethod.Get, "/build-variables");
        Assert.DoesNotContain(value, view.Text);
        Assert.True(view.Body.GetProperty("variables")[0].GetProperty("secret").GetBoolean());
        Assert.True(view.Body.GetProperty("variables")[0].GetProperty("used").GetBoolean());
        Assert.DoesNotContain(value, await f.EverythingStoredAsync());
        Assert.DoesNotContain("push-password", await f.EverythingStoredAsync());
    }

    [PostgresFact]
    public async Task Without_the_source_the_variables_are_kept_for_the_next_push_and_nothing_is_built()
    {
        await using var f = await Fixture.StartAsync(withSource: false);
        var change = await f.SetAsync("VITE_API", "x");
        Assert.Equal(HttpStatusCode.OK, change.Status);
        Assert.Equal(JsonValueKind.Null, change.Body.GetProperty("buildId").ValueKind);
        Assert.Contains("awid deploy push", change.Body.GetProperty("message").GetString());
        Assert.False(await f.WorkAsync());
        var view = await f.ViewAsync();
        Assert.Equal("no_source", view.GetProperty("automatic").GetProperty("state").GetString());
        Assert.True(view.GetProperty("pending").GetBoolean());

        // The next push says which variables it built with: then nothing waits any more. A push that read older ones does not.
        async Task PushAsync(string revision) => Assert.True((await f.App.Client.SendAsync(f.App.Request(HttpMethod.Put, $"/api/deploy/deployments/{Id}", new
        {
            name = "test-app", imageRef = Image.Replace(new string('a', 64), new string('c', 64)), port = 8080, memoryMb = 256, cpuCores = 0.25, diskMb = 512, healthCheckPath = "/health", buildVariablesRevision = revision,
        }))).IsSuccessStatusCode);
        await PushAsync("0123456789abcdef");
        Assert.True((await f.ViewAsync()).GetProperty("pending").GetBoolean());
        await PushAsync(view.GetProperty("revision").GetString()!);
        Assert.False((await f.ViewAsync()).GetProperty("pending").GetBoolean());
    }

    [PostgresFact]
    public async Task A_failed_build_changes_nothing_and_says_why()
    {
        await using var f = await Fixture.StartAsync();
        f.App.Builder.Status = id => new(id, BuildState.Failed, null, "The build failed. The log says why.", "npm error missing script: build\n");
        var id = (await f.SetAsync("COMMON", "1")).Body.GetProperty("buildId").GetString();
        await f.WorkAsync();
        Assert.Equal(Image, (await f.RowAsync()).ImageRef);
        Assert.Empty(f.App.Runtime.ReplaceCalls);
        var build = await f.SendAsync(HttpMethod.Get, $"/builds/{id}");
        Assert.Equal("failed", build.Body.GetProperty("build").GetProperty("status").GetString());
        Assert.Contains("missing script", build.Text);
        Assert.Contains(f.App.Events.All, e => e.Type == DeploymentEventTypes.BuildFailed);
        Assert.Single(f.App.PushCredentials.Revoked);
    }

    [PostgresFact]
    public async Task An_image_that_does_not_start_is_rolled_back_like_any_update()
    {
        await using var f = await Fixture.StartAsync();
        f.App.Runtime.ReplaceBehavior = (_, _) => throw new RuntimeException("did not become healthy", HttpStatusCode.BadGateway) { RolledBack = true };
        await f.SetAsync("COMMON", "1");
        await f.WorkAsync();
        Assert.Equal(Image, (await f.RowAsync()).ImageRef);
        Assert.Equal("failed", StatusOf(await f.ViewAsync()));
    }

    [PostgresFact]
    public async Task A_build_can_be_cancelled_and_somebody_elses_cannot_be_seen()
    {
        await using var f = await Fixture.StartAsync();
        var id = (await f.SetAsync("COMMON", "1")).Body.GetProperty("buildId").GetString();
        var stranger = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await f.SendAsync(HttpMethod.Get, $"/builds/{id}", user: stranger)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await f.SendAsync(HttpMethod.Delete, $"/builds/{id}", user: stranger)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await f.SendAsync(HttpMethod.Get, "/build-variables", user: stranger)).Status);

        f.App.Builder.Status = b =>
        {
            f.SendAsync(HttpMethod.Delete, $"/builds/{id}").GetAwaiter().GetResult();
            return new(b, BuildState.Running, null, null, "working\n");
        };
        await f.WorkAsync();
        Assert.Equal("canceled", StatusOf(await f.ViewAsync()));
        Assert.Single(f.App.Builder.Cancelled);
        Assert.Empty(f.App.Runtime.ReplaceCalls);
    }

    [PostgresFact]
    public async Task Builds_are_limited_per_hour_and_wait_when_the_builder_or_the_registry_is_busy()
    {
        await using var f = await Fixture.StartAsync();
        f.App.PushCredentials.Failure = new PushCredentialException("A push of yours is running.", retry: true);
        await f.SetAsync("COMMON", "0");
        Assert.False(await f.WorkAsync());
        Assert.Equal("queued", StatusOf(await f.ViewAsync()));
        f.App.PushCredentials.Failure = null;
        Assert.True(await f.WorkAsync());

        for (var i = 1; i < f.App.Options.BuildsPerUserPerHour; i++)
        {
            Assert.NotNull((await f.SetAsync("COMMON", $"{i}")).Body.GetProperty("buildId").GetString());
            await f.WorkAsync();
        }
        var refused = await f.SetAsync("COMMON", "last");
        Assert.Equal(HttpStatusCode.OK, refused.Status);
        Assert.Equal(JsonValueKind.Null, refused.Body.GetProperty("buildId").ValueKind);
        Assert.True((await f.ViewAsync()).GetProperty("pending").GetBoolean());
    }

    [PostgresFact]
    public async Task A_source_for_another_image_or_with_paths_that_leave_the_context_is_refused()
    {
        await using var f = await Fixture.StartAsync(withSource: false);
        Assert.Equal(HttpStatusCode.Conflict, (await SourceArchives.PutAsync(f.App, Id, SourceArchives.Make(Image.Replace(new string('a', 64), new string('b', 64))))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SourceArchives.PutAsync(f.App, Id, "not an archive"u8.ToArray())).StatusCode);
        var escaping = SourceArchives.Make(Image, more: tar => tar.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "context/../../etc/x") { DataStream = new MemoryStream([1]) }));
        Assert.Equal(HttpStatusCode.BadRequest, (await SourceArchives.PutAsync(f.App, Id, escaping)).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await f.ViewAsync()).GetProperty("source").ValueKind);
    }

    [PostgresFact]
    public async Task The_source_is_encrypted_at_rest_and_gone_when_its_owner_removes_it()
    {
        await using var f = await Fixture.StartAsync();
        var file = Assert.Single(Directory.GetFiles(f.App.Options.SourceDirectory, "*", SearchOption.AllDirectories));
        var bytes = await File.ReadAllBytesAsync(file);
        Assert.False(bytes is [0x1f, 0x8b, ..]);
        Assert.Equal(HttpStatusCode.NoContent, (await f.SendAsync(HttpMethod.Delete, "/source")).Status);
        Assert.Empty(Directory.GetFiles(f.App.Options.SourceDirectory, "*", SearchOption.AllDirectories));
    }
}
