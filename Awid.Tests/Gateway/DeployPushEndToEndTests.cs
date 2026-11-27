using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Cli.Deploy;
using Awid.ControlPlane.Services;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Awid.Tests.Cli;
using Awid.Tests.Deploy;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>
/// Stage 5: the REAL CLI (<c>awid deploy push</c> / <c>status</c>) through the REAL Gateway (CLI-token authentication, CSRF and email gates, the update timeout, the audit trail) to the
/// REAL Deploy API (its endpoints, updater and in-memory repository; only the Runtime Manager and docker are faked). The first push creates, the second updates the same deployment,
/// and an update that outlives the Gateway's timeout is neither lost nor repeated: the CLI reads the status until it can say what became of it.
/// </summary>
public sealed class DeployPushEndToEndTests
{
    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static PushTiming Fast => new(TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500));

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _work = Path.Combine(Path.GetTempPath(), "awid-push-e2e", Guid.NewGuid().ToString("N"));
        private readonly Timeline _timeline = new();
        private string _token = "";

        public string Work => _work;
        public string Token => _token;

        public DeployApp Deploy { get; private set; } = null!;
        public ControlPlaneHost Host { get; private set; } = null!;
        public Guid UserId { get; private set; }
        public FakeDocker Docker { get; }
        public StringWriter Out { get; } = new();
        public StringWriter Err { get; } = new();
        public string Everything => Out + Err.ToString();

        /// <summary>
        /// Waits until the CLI has WRITTEN <paramref name="text"/> (it saw the Gateway's 504 and then the deployment still updating). The tests used to sleep a fixed 2.5 seconds and assume the CLI had got that
        /// far; on a loaded CI runner the 504 arrives late, the update finishes first, and the CLI never sees it "still applying". Waiting for what the CLI actually reports removes the assumption.
        /// </summary>
        public async Task WaitForOutputAsync(string text, TimeSpan? limit = null)
        {
            var until = DateTime.UtcNow + (limit ?? TimeSpan.FromSeconds(60));
            while (DateTime.UtcNow < until)
            {
                string written;
                try { written = Out.ToString(); }
                catch (ArgumentException) { written = ""; }   // read while the CLI is writing: try again
                if (written.Contains(text, StringComparison.Ordinal)) return;
                await Task.Delay(50);
            }

            Assert.Fail($"The CLI never wrote '{text}'. Its output so far:{Environment.NewLine}{Everything}");
        }

        public Rig() { Docker = new FakeDocker(_timeline); Directory.CreateDirectory(_work); }

        public static async Task<Rig> StartAsync(string? gatewayUpdateTimeout = null, string email = "push-e2e@example.com")
        {
            var rig = new Rig { Deploy = DeployApp.Start() };
            var settings = new Dictionary<string, string?>
            {
                ["Gateway:GatewayDeployServiceTokenSha256"] = Sha256(DeployApp.Token),
                ["Gateway:GatewayDeployServiceSecret"] = DeployApp.Token,
                ["Gateway:DeployApiUrl"] = rig.Deploy.Address,
            };
            if (gatewayUpdateTimeout is not null) settings["Gateway:DeployUpdateTimeout"] = gatewayUpdateTimeout;
            rig.Host = await ControlPlaneHost.StartAsync(settings);

            using var user = await rig.Host.CreateUserAsync(email);
            await using var scope = rig.Host.Gateway.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
            var row = await db.Users.SingleAsync(u => u.Email == email);
            rig.UserId = row.Id;
            var created = await scope.ServiceProvider.GetRequiredService<AccessTokenService>().CreateAsync(row.Id, "push e2e", DateTimeOffset.UtcNow.AddDays(1), null, CancellationToken.None);
            rig._token = created!.Secret;
            return rig;
        }

        public string Repository => $"{DeployApp.AcrHost}/{UserId:D}/app";
        public string Digest(char c) => $"{Repository}@sha256:{new string(c, 64)}";

        /// <summary>Writes awid.toml and tells the fake docker which digest a push produces.</summary>
        public void Project(char digest, int port = 8080)
        {
            File.WriteAllText(Path.Combine(_work, "awid.toml"), $"name = \"test-app\"\nimage = \"{Repository}\"\nport = {port}\n");
            Docker.RepoDigestsJson = JsonSerializer.Serialize(new[] { Digest(digest) });
        }

        private DeployCommand Command(PushTiming? timing)
        {
            var env = new Dictionary<string, string> { ["AWID_TOKEN"] = _token };
            return new DeployCommand(Out, Err, new CliSettings(Path.Combine(_work, "cfg"), n => env.GetValueOrDefault(n)), _work, Docker, _ => null, Path.Combine(_work, "tmp"), timing ?? Fast);
        }

        private string GatewayUrl => Host.Gateway.BaseUri.GetLeftPart(UriPartial.Authority);

        public Task<int> PushAsync(PushTiming? timing = null) =>
            Command(timing).RunAsync(CommandLine.Parse(["push", "--gateway", GatewayUrl]), CancellationToken.None);

        public Task<int> StatusAsync(params string[] args) =>
            Command(null).RunAsync(CommandLine.Parse(["status", "--gateway", GatewayUrl, .. args]), CancellationToken.None);

        public Deployment OnlyRow => Assert.Single(Deploy.Repo.All);

        public async Task<List<string>> AuditTypesAsync()
        {
            await using var scope = Host.Gateway.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
            return await db.AuditEvents.AsNoTracking().Where(a => a.Type.StartsWith("deploy.")).OrderBy(a => a.CreatedAt).Select(a => a.Type).ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await Deploy.DisposeAsync();
            try { Directory.Delete(_work, recursive: true); } catch (IOException) { /* a temp folder */ }
        }
    }

    private static StartResponse Applied(StartRequest r) => new()
    {
        DeploymentId = r.DeploymentId, ContainerId = "n1", PublicUrl = "https://test-app.awid.tech",
        AppliedMemoryMb = r.MemoryMb, AppliedCpuCores = r.CpuCores, AppliedDiskMb = r.DiskMb, AppliedPidsLimit = r.PidsLimit,
    };

    [PostgresFact]
    public async Task The_first_push_creates_and_the_second_updates_the_same_deployment_with_the_same_id_and_url()
    {
        await using var rig = await Rig.StartAsync();
        rig.Project('a');

        var first = await rig.PushAsync();
        Assert.True(first == ExitCodes.Success, rig.Everything);
        var created = rig.OnlyRow;
        var id = created.DeploymentId;
        var url = created.PublicUrl;
        Assert.Contains("Deployment created!", rig.Out.ToString());

        rig.Project('b', port: 9090);                                                            // a new build and a changed setting
        var second = await rig.PushAsync();

        Assert.True(second == ExitCodes.Success, rig.Everything);
        var row = rig.OnlyRow;                                                                   // still ONE deployment
        Assert.Equal((id, url), (row.DeploymentId, row.PublicUrl));
        Assert.Equal((rig.Digest('b'), 9090), (row.ImageRef, row.Port));
        Assert.Single(rig.Deploy.Runtime.StartCalls);                                            // created once ...
        var replace = Assert.Single(rig.Deploy.Runtime.ReplaceCalls);                            // ... then replaced in place
        Assert.Equal((id, rig.Digest('b'), 9090), (replace.DeploymentId, replace.ImageRef, replace.Port));
        Assert.Contains("Deployment updated!", rig.Out.ToString());
        Assert.Equal(2, rig.Out.ToString().Split($"ID:     {id}").Length - 1);                      // both pushes reported the same id
        Assert.NotNull(row.UpdatedAt);
        Assert.Equal(["deploy.created", "deploy.updated"], await rig.AuditTypesAsync());
    }

    [PostgresFact]
    public async Task Status_without_an_id_finds_the_deployment_by_the_name_in_awid_toml_and_shows_the_last_update()
    {
        await using var rig = await Rig.StartAsync();
        rig.Project('a');
        Assert.Equal(ExitCodes.Success, await rig.PushAsync());
        rig.Project('b');
        Assert.Equal(ExitCodes.Success, await rig.PushAsync());

        var exit = await rig.StatusAsync();

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        var text = rig.Out.ToString();
        Assert.Contains($"ID:            {rig.OnlyRow.DeploymentId}", text);
        Assert.Contains("Name:          test-app", text);
        Assert.Contains("Updated:       ", text);
    }

    [PostgresFact]
    public async Task An_update_that_outlives_the_gateways_timeout_is_confirmed_by_the_cli_without_being_sent_twice()
    {
        await using var rig = await Rig.StartAsync(gatewayUpdateTimeout: "00:00:01");
        rig.Project('a');
        Assert.Equal(ExitCodes.Success, await rig.PushAsync());
        rig.Project('b');
        var release = new TaskCompletionSource();
        rig.Deploy.Runtime.ReplaceBehavior = async (req, _) => { await release.Task; return Applied(req); };

        var push = rig.PushAsync();
        await rig.WaitForOutputAsync("still applying the update");                               // the Gateway has answered 504 and the CLI has seen the update still running
        Assert.False(push.IsCompleted, "the CLI should be waiting for the outcome, not have given up or finished");
        release.SetResult();
        var exit = await push;

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        var text = rig.Out.ToString();
        Assert.Contains("will NOT be sent again", text);
        Assert.Contains("still applying the update", text);
        Assert.Contains("Update confirmed: the new version was applied.", text);
        Assert.Single(rig.Deploy.Runtime.ReplaceCalls);                                          // sent once, by one request
        Assert.Equal(rig.Digest('b'), rig.OnlyRow.ImageRef);
        Assert.Contains("deploy.update_unconfirmed", await rig.AuditTypesAsync());               // what the Gateway could and could not see
    }

    [PostgresFact]
    public async Task An_update_that_outlives_the_timeout_and_is_then_rolled_back_is_reported_as_not_applied_with_the_reason()
    {
        await using var rig = await Rig.StartAsync(gatewayUpdateTimeout: "00:00:01");
        rig.Project('a');
        Assert.Equal(ExitCodes.Success, await rig.PushAsync());
        var before = rig.OnlyRow.UpdatedAt;
        rig.Project('b');
        var release = new TaskCompletionSource();
        rig.Deploy.Runtime.ReplaceBehavior = async (_, _) =>
        {
            await release.Task;
            throw new RuntimeException("rejected", HttpStatusCode.BadGateway, "the image could not be pulled") { RolledBack = true };
        };

        var push = rig.PushAsync();
        await rig.WaitForOutputAsync("still applying the update");
        release.SetResult();
        var exit = await push;

        Assert.Equal(ExitCodes.Error, exit);
        var err = rig.Err.ToString();
        Assert.Contains("did NOT take effect", err);
        Assert.Contains("the previous version was restored", err);                               // the platform's own reason, from the deployment's last error
        Assert.DoesNotContain("Update confirmed", rig.Out.ToString());
        Assert.Single(rig.Deploy.Runtime.ReplaceCalls);
        var row = rig.OnlyRow;
        Assert.Equal((rig.Digest('a'), before), (row.ImageRef, row.UpdatedAt));                  // the previous configuration is the one of record
        Assert.Null(row.StoppedAt);                                                              // and the deployment was never deleted
    }

    [PostgresFact]
    public async Task A_definite_failure_is_reported_at_once_with_the_platforms_message_and_leaves_the_deployment_as_it_was()
    {
        await using var rig = await Rig.StartAsync();
        rig.Project('a');
        Assert.Equal(ExitCodes.Success, await rig.PushAsync());
        rig.Project('b');
        rig.Deploy.Runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(
            new RuntimeException("rejected", HttpStatusCode.UnprocessableEntity, "The image declares VOLUME (/data).") { RolledBack = true });

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("VOLUME", rig.Err.ToString());
        Assert.Contains("previous version was restored", rig.Err.ToString());
        Assert.Single(rig.Deploy.Runtime.ReplaceCalls);
        Assert.Equal(rig.Digest('a'), rig.OnlyRow.ImageRef);
        Assert.Null(rig.OnlyRow.StoppedAt);
        Assert.Contains("deploy.update_failed", await rig.AuditTypesAsync());
    }

    [PostgresFact]
    public async Task A_second_push_while_an_update_is_still_running_is_refused_not_run_alongside()
    {
        await using var rig = await Rig.StartAsync();
        rig.Project('a');
        Assert.Equal(ExitCodes.Success, await rig.PushAsync());
        rig.Project('b');
        var inReplace = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        rig.Deploy.Runtime.ReplaceBehavior = async (req, _) => { inReplace.TrySetResult(); await release.Task; return Applied(req); };
        var running = rig.PushAsync();
        await inReplace.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var other = new Rig2(rig);
        var exit = await other.PushAsync();                                                       // a second terminal

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains("already in progress", other.Err.ToString());                             // refused before building anything
        Assert.Empty(other.Docker.Verb("build"));
        release.SetResult();
        Assert.Equal(ExitCodes.Success, await running);
        Assert.Single(rig.Deploy.Runtime.ReplaceCalls);
    }

    /// <summary>A second CLI process of the same user, project and gateway (its own output and docker).</summary>
    private sealed class Rig2
    {
        private readonly Rig _rig;
        public StringWriter Err { get; } = new();
        public FakeDocker Docker { get; } = new(new Timeline());
        public Rig2(Rig rig) { _rig = rig; }

        public async Task<int> PushAsync()
        {
            // Reuse the first rig's project folder and token, with this process's own writers and docker.
            var work = _rig.Work;
            var env = new Dictionary<string, string> { ["AWID_TOKEN"] = _rig.Token };
            Docker.RepoDigestsJson = _rig.Docker.RepoDigestsJson;
            var command = new DeployCommand(new StringWriter(), Err, new CliSettings(Path.Combine(work, "cfg2"), n => env.GetValueOrDefault(n)), work, Docker, _ => null, Path.Combine(work, "tmp2"), Fast);
            return await command.RunAsync(CommandLine.Parse(["push", "--gateway", _rig.Host.Gateway.BaseUri.GetLeftPart(UriPartial.Authority)]), CancellationToken.None);
        }
    }
}
