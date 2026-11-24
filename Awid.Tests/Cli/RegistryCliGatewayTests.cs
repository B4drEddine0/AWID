using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Cli.Deploy;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Registry;
using Awid.ControlPlane.Services;
using Awid.Gateway.Registry;
using Awid.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Awid.Tests.Cli;

/// <summary>
/// The whole chain with nothing in between replaced except Docker, Azure and the Deploy API: the real CLI command, the real Gateway (sessions, bearer tokens, entitlements, the
/// registry service, PostgreSQL), a strict fake ARM, and a fake docker. This is the test that pins the CLI's idea of <c>/api/registry</c> to the server's actual answers.
/// </summary>
public sealed class RegistryCliGatewayTests
{
    private const string ServiceSecret = "cli-gateway-secret";

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed class Rig : IAsyncDisposable
    {
        private readonly WebApplication _deployApi;
        public Timeline Timeline { get; } = new();
        public FakeDocker Docker { get; }
        public FakeAzure Azure { get; }
        public ControlPlaneHost Host { get; }
        public Guid UserId { get; }
        public string Bearer { get; }
        public string Work { get; } = Path.Combine(Path.GetTempPath(), "awid-cli-gateway", Guid.NewGuid().ToString("N"));
        private readonly List<string> _bodies;
        public StringWriter Out { get; } = new();
        public StringWriter Err { get; } = new();

        private Rig(FakeAzure azure, ControlPlaneHost host, WebApplication deployApi, Guid userId, string bearer, FakeDocker docker, List<string> bodies)
        {
            _bodies = bodies;
            Azure = azure;
            Host = host;
            _deployApi = deployApi;
            UserId = userId;
            Bearer = bearer;
            Docker = docker;
            Directory.CreateDirectory(Path.Combine(Work, "tmp"));
        }

        public static async Task<Rig> StartAsync(bool registryEnabled = true)
        {
            var azure = await FakeAzure.StartAsync();
            var bodies = new List<string>();
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var deployApi = builder.Build();
            deployApi.Map("/api/deploy/{**rest}", async (HttpContext context) =>
            {
                // Shaped like the real Deploy API: a push first looks for a deployment of its name (none yet), and only then creates one.
                if (context.Request.Method == "GET") return Results.Json(Array.Empty<object>());
                using var reader = new StreamReader(context.Request.Body);
                var body = await reader.ReadToEndAsync();
                lock (bodies) bodies.Add(body);
                return Results.Json(new { deploymentId = "dep-1", name = "app", publicUrl = "https://app.example.test", status = "starting" }, statusCode: 201);
            });
            await deployApi.StartAsync();
            var deployUrl = deployApi.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

            var settings = new Dictionary<string, string?>
            {
                ["Gateway:GatewayDeployServiceTokenSha256"] = Sha256(ServiceSecret),
                ["Gateway:GatewayDeployServiceSecret"] = ServiceSecret,
                ["Gateway:DeployApiUrl"] = deployUrl,
            };
            if (registryEnabled)
            {
                settings["Gateway:Registry:Enabled"] = "true";
                settings["Gateway:Registry:SubscriptionId"] = FakeAzure.Subscription;
                settings["Gateway:Registry:ResourceGroup"] = FakeAzure.ResourceGroup;
                settings["Gateway:Registry:RegistryName"] = FakeAzure.RegistryName;
                settings["Gateway:Registry:LoginServer"] = "awiddeploy.azurecr.io";
                settings["Gateway:Registry:ManagedIdentityClientId"] = FakeAzure.ClientId;
            }

            var endpoints = RegistryIssuerHarness.TestEndpoints(azure.BaseUri, azure.BaseUri);
            var host = await ControlPlaneHost.StartAsync(settings, configureServices: s =>
            {
                s.AddSingleton(endpoints);
                s.AddSingleton(new RegistryJanitorOptions { Run = false });
            });
            await host.CreateUserAsync("cli@example.test");
            Guid userId;
            string bearer;
            await using (var scope = host.Gateway.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
                var user = await db.Users.SingleAsync(u => u.Email == "cli@example.test");
                db.BetaEntitlements.Add(new BetaEntitlement { Id = Guid.NewGuid(), UserId = user.Id, Product = "deploy", GrantedAt = DateTimeOffset.UtcNow });
                var token = await scope.ServiceProvider.GetRequiredService<AccessTokenService>().CreateAsync(user.Id, "cli test", DateTimeOffset.UtcNow.AddDays(1), null, CancellationToken.None);
                await db.SaveChangesAsync();
                (userId, bearer) = (user.Id, token!.Secret);
            }

            var rig = new Rig(azure, host, deployApi, userId, bearer, new FakeDocker(new Timeline()), bodies);
            rig.Docker.RepoDigestsJson = JsonSerializer.Serialize(new[] { $"awiddeploy.azurecr.io/{userId:D}/app@sha256:{new string('e', 64)}" });
            Directory.CreateDirectory(rig.Work);
            File.WriteAllText(Path.Combine(rig.Work, "awid.toml"), $"name = \"app\"\nimage = \"awiddeploy.azurecr.io/{userId:D}/app\"\n");
            return rig;
        }

        public IReadOnlyList<string> Deployments { get { lock (_bodies) return [.. _bodies]; } }

        public Task<int> RunAsync(params string[] args)
        {
            var env = new Dictionary<string, string> { ["AWID_TOKEN"] = Bearer };
            var settings = new CliSettings(Path.Combine(Work, "cfg"), name => env.GetValueOrDefault(name));
            var command = new DeployCommand(Out, Err, settings, Work, Docker, _ => null, Path.Combine(Work, "tmp"));
            return command.RunAsync(CommandLine.Parse([.. args, "--gateway", Host.Gateway.BaseUri.ToString()]), CancellationToken.None);
        }

        public Task<List<RegistryCredential>> RowsAsync()
        {
            return Task.Run(async () =>
            {
                await using var scope = Host.Gateway.Services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<AwidDbContext>().RegistryCredentials.AsNoTracking().OrderBy(c => c.RequestedAt).ToListAsync();
            });
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await _deployApi.StopAsync();
            await _deployApi.DisposeAsync();
            await Azure.DisposeAsync();
            if (Directory.Exists(Work)) Directory.Delete(Work, recursive: true);
        }
    }

    [PostgresFact]
    public async Task A_real_push_issues_a_confined_credential_pushes_with_it_revokes_it_and_the_janitor_removes_it_from_azure()
    {
        await using var rig = await Rig.StartAsync();

        var exit = await rig.RunAsync("push");

        Assert.True(exit == ExitCodes.Success, rig.Out.ToString() + rig.Err.ToString());
        var row = Assert.Single(await rig.RowsAsync());
        Assert.Equal(RegistryCredentialStates.Revoking, row.State);                           // revoked by the CLI as soon as the digest was known
        Assert.Equal(RegistryRevokeReasons.RevokedByUser, row.RevokeReason);
        Assert.Equal($"repositories/{rig.UserId:D}/*/content/read,repositories/{rig.UserId:D}/*/content/write", rig.Azure.ScopeMaps[row.ScopeMapName]);

        var push = rig.Docker.Verb("push").Single();
        using var config = JsonDocument.Parse(push.ConfigJson!);
        var auth = config.RootElement.GetProperty("auths").GetProperty("awiddeploy.azurecr.io").GetProperty("auth").GetString()!;
        Assert.Equal($"{row.TokenName}:{rig.Azure.Password}", Encoding.UTF8.GetString(Convert.FromBase64String(auth)));   // the credential the server issued
        Assert.DoesNotContain(rig.Azure.Password, rig.Out.ToString() + rig.Err.ToString());
        Assert.Equal($"awiddeploy.azurecr.io/{rig.UserId:D}/app@sha256:{new string('e', 64)}", JsonDocument.Parse(Assert.Single(rig.Deployments)).RootElement.GetProperty("imageRef").GetString());

        await using var scope = rig.Host.Gateway.Services.CreateAsyncScope();
        var janitor = scope.ServiceProvider.GetRequiredService<RegistryCredentialJanitor>();
        Assert.Equal(1, (await janitor.RunOnceAsync(default)).Closed);
        Assert.Empty(rig.Azure.Tokens);                                                       // the password stopped working
        Assert.Empty(rig.Azure.ScopeMaps);
    }

    [PostgresFact]
    public async Task A_credential_in_the_way_is_explained_from_the_servers_real_409_and_revoking_it_from_the_cli_lets_the_next_push_through()
    {
        await using var rig = await Rig.StartAsync();
        // An earlier (interrupted) push left a credential behind.
        using var http = new HttpClient { BaseAddress = rig.Host.Gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", rig.Bearer);
        http.DefaultRequestHeaders.Add("X-Awid-Csrf", "1");
        Assert.Equal(System.Net.HttpStatusCode.Created, (await http.PostAsync("/api/registry/credentials", null)).StatusCode);
        var leftover = (await rig.RowsAsync()).Single();

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("registry", "status"));
        Assert.Contains(leftover.Id.ToString(), rig.Out.ToString());
        Assert.Contains("active", rig.Out.ToString());

        Assert.Equal(ExitCodes.Error, await rig.RunAsync("push"));
        Assert.Contains(leftover.Id.ToString(), rig.Err.ToString());
        Assert.Contains("awid deploy registry revoke", rig.Err.ToString());
        Assert.Empty(rig.Docker.Verb("push"));
        Assert.Equal(1, (await rig.RowsAsync()).Count);                                       // the CLI never superseded it

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("registry", "revoke"));
        Assert.Equal(RegistryCredentialStates.Revoking, (await rig.RowsAsync()).Single().State);
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("push"));
        Assert.Equal(2, (await rig.RowsAsync()).Count);
    }

    [PostgresFact]
    public async Task A_gateway_without_the_registry_feature_keeps_the_old_push_working()
    {
        await using var rig = await Rig.StartAsync(registryEnabled: false);

        var exit = await rig.RunAsync("push");

        Assert.True(exit == ExitCodes.Success, rig.Out.ToString() + rig.Err.ToString());
        Assert.All(rig.Docker.Calls, c => Assert.Empty(c.Environment));
        Assert.Empty(await rig.RowsAsync());
        Assert.Single(rig.Deployments);
    }
}
