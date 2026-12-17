using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Awid.Deploy;
using Awid.Runtime;
using Awid.Tests.Cli.Init;
using Awid.Tests.Deploy;
using Awid.Tests.Infrastructure;
using Awid.Tests.Runtime;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Awid.Tests.EndToEnd;

/// <summary>Needs both a Docker daemon (AWID_DOCKER_SMOKE=1) and a PostgreSQL (AWID_TEST_POSTGRES).</summary>
public sealed class RealPlatformFactAttribute : FactAttribute
{
    public RealPlatformFactAttribute() => Skip = new DockerSmokeFactAttribute().Skip ?? new PostgresFactAttribute().Skip;
}

public sealed class RealPlatformTheoryAttribute : TheoryAttribute
{
    public RealPlatformTheoryAttribute() => Skip = new RealPlatformFactAttribute().Skip;
}

/// <summary>
/// AWID Deploy with nothing between the API and the containers faked: the Deploy API on PostgreSQL, its real client, the Runtime Manager's real endpoints, and real containers pulled from a
/// real registry on this machine. Only the web server's admin API, the firewall verdict and the account's plan are stand-ins. Apps are called from the web server's container, over the
/// deployment's own network, as in production.
/// </summary>
internal sealed class RealPlatform : IAsyncDisposable
{
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _images = [];
    private readonly string _registryContainer, _web;
    private readonly StringBuilder _problems = new();
    private PostgresTestDatabase _database = null!;
    private WebApplication _runtime = null!;
    private IDockerClient _docker = null!;
    private ContainerManager _containers = null!;
    private NetworkManager _networks = null!;
    public DeployApp App { get; private set; } = null!;

    /// <summary>A name for this machine's registry that Docker, and a build container, can both use (nip.io answers with the address in the name; 127.0.0.0/8 needs no HTTPS).</summary>
    public string Registry { get; private set; } = "";
    public string Image(string name) => $"{Registry}/{DeployApp.UserId:D}/{name}";

    private RealPlatform() => (_registryContainer, _web) = ("awid-e2e-registry-" + _run, "awid-e2e-web-" + _run);

    public static async Task<RealPlatform> StartAsync()
    {
        var platform = new RealPlatform();
        try { await platform.StartCoreAsync(); return platform; }
        catch { await platform.DisposeAsync(); throw; }
    }

    private async Task StartCoreAsync()
    {
        // Docker Desktop takes a registry without HTTPS on any port of a loopback name. Docker on Linux must be told the name and port (.github/workflows/docker-smoke.yml).
        var wanted = Environment.GetEnvironmentVariable("AWID_TEST_REGISTRY_PORT") is { Length: > 0 } p ? p : "0";
        Must(Run("run", "-d", "--name", _registryContainer, "-p", wanted + ":5000", "registry:2"));
        var port = Must(Run("port", _registryContainer, "5000/tcp")).Split('\n')[0].Trim().Split(':')[^1];
        Registry = $"awid-e2e.127.0.0.1.nip.io:{port}";
        Must(Run("run", "-d", "--name", _web, "busybox:1.36", "sleep", "7200"));

        _docker = BuildHosts.Wrap(new DockerClientConfiguration().CreateClient(), Registry.Split(':')[0]);
        var gate = new FakeGate();
        var options = Microsoft.Extensions.Options.Options.Create(new RuntimeOptions
        {
            CaddyContainerName = _web, AcrHostname = Registry, CapacityMode = CapacityMode.TestingUnlimited, DisableContainerIpv6 = false,
            BuilderImage = BuilderImage, BuildAllowInsecureRegistry = true, BuildDiskMb = 0, TenantAddressPool = "172.16.0.0/12",   // whatever this Docker hands out
        });
        var (locks, registry, clock) = (new KeyedLocks(), new DeploymentRegistry(), TimeProvider.System);
        _networks = new NetworkManager(_docker, gate, options, locks, new Problems<NetworkManager>(_problems));
        var images = new ImageStorage(_docker, options, clock, new Problems<ImageStorage>(_problems));
        _containers = new ContainerManager(_docker, _networks, gate, new FakeCredentials(), images, options, new Problems<ContainerManager>(_problems));
        var capacity = new CapacityManager(_containers, locks, options, new Problems<CapacityManager>(_problems));
        var caddy = new CaddyClient(new HandlerFactory(new FakeCaddy()), gate, options, locks, new Problems<CaddyClient>(_problems), clock);
        var deployments = new DeploymentService(_containers, caddy, registry, locks, gate, capacity, new HandlerFactory(new FromTheWebServer(_web)), options, new Problems<DeploymentService>(_problems));
        var reconciler = new RuntimeReconciler(_containers, _networks, caddy, deployments, registry, locks, gate, options, clock, new Problems<RuntimeReconciler>(_problems));
        var builds = new ImageBuilder(_docker, _networks, gate, locks, options, new Problems<ImageBuilder>(_problems));
        var inventory = new DeploymentInventory(_containers, _networks, caddy, registry, new Problems<DeploymentInventory>(_problems), builds);
        var diagnostics = new RuntimeDiagnostics(gate, capacity, _containers, images, registry, reconciler, options);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _runtime = builder.Build();
        SocketApiEndpoints.Map(_runtime, deployments, _containers, registry, inventory, diagnostics, gate, options, new Problems<RealPlatform>(_problems));
        BuildApiEndpoints.Map(_runtime, builds, new Problems<RealPlatform>(_problems));
        await _runtime.StartAsync();

        _database = await PostgresTestDatabase.CreateAsync();
        await using (var open = PostgresDeployDatabase.Open(_database.ConnectionString)) await open.Database.MigrateAsync();
        App = DeployApp.Start(o => o.AcrHostname = Registry, maxDeployments: 5, database: _database.ConnectionString, services: s =>
        {
            var port = new Uri(_runtime.Urls.First()).Port;   // a loopback port in place of the production Unix socket
            s.AddHttpClient("runtime-socket").ConfigureHttpClient(c => c.Timeout = Timeout.InfiniteTimeSpan).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectCallback = async (_, ct) =>
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    await socket.ConnectAsync(IPAddress.Loopback, port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                },
            });
            s.AddScoped<RuntimeClient>();
            s.AddScoped<IRuntimeClient>(sp => sp.GetRequiredService<RuntimeClient>());
            s.AddScoped<IImageBuildClient>(sp => sp.GetRequiredService<RuntimeClient>());
        });
        App.PushCredentials.Host = Registry;
    }

    public const string BuilderImage = "ghcr.io/osscontainertools/kaniko@sha256:8270cd5da1d57d522285d3761bbd3d8dbfea6d9cbf90e8105cc2f5251015827e";

    // ---- what a developer does --------------------------------------------------------------------------------------------------------

    /// <summary>Builds the project folder and pushes it, as <c>awid deploy push</c> does; returns the reference with its digest.</summary>
    public string Push(string directory, string name, params string[] buildOptions)
    {
        var tag = Image(name) + ":latest";
        Must(RunIn(directory, 1800, ["build", "--platform", "linux/amd64", "--provenance=false", "-t", tag, .. buildOptions, "."]));
        // Docker Desktop's own proxy sometimes does not answer in time: a push may be repeated.
        for (var left = 2; left > 0 && Run("push", tag).Code != 0; left--) ;
        Must(Run("push", tag));
        _images.Add(tag);
        return Must(Run("image", "inspect", tag, "--format", "{{range .RepoDigests}}{{println .}}{{end}}")).Split('\n').First(d => d.StartsWith(Image(name) + "@", StringComparison.Ordinal)).Trim();
    }

    public async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expect = HttpStatusCode.OK)
    {
        using var request = App.Request(method, "/api/deploy" + path, body);
        using var response = await App.Client.SendAsync(request, new CancellationTokenSource(TimeSpan.FromMinutes(3)).Token);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expect, $"{method} {path}: {(int)response.StatusCode} {text}\n{_problems}");
        Answers.Append(text).Append('\n');
        return text.Length > 0 && text[0] is '{' or '[' ? JsonDocument.Parse(text).RootElement : default;
    }

    /// <summary>Everything the API answered to the browser so far.</summary>
    public StringBuilder Answers { get; } = new();

    public async Task<string> DeployAsync(string name, string image, int memoryMb = 512) =>
        (await SendAsync(HttpMethod.Post, "/deployments", new { name, imageRef = image, port = 8080, memoryMb, cpuCores = 1.0, diskMb = 1024, healthCheckPath = "/health" }, HttpStatusCode.Created)).GetProperty("deploymentId").GetString()!;

    public Task SetEnvAsync(string id, params (string Name, string Value, bool Secret)[] variables) =>
        SendAsync(HttpMethod.Post, $"/deployments/{id}/env", new { set = variables.Select(v => new { name = v.Name, value = v.Value, secret = v.Secret }) });

    /// <summary>What the app answers at a path, from the web server's side of its network; waits for it to start.</summary>
    public async Task<string> GetAsync(string id, string path, int seconds = 120)
    {
        var until = Stopwatch.StartNew();
        while (true)
        {
            var (code, output) = Run("exec", _web, "wget", "-q", "-T", "5", "-O", "-", $"http://{Address(id)}:8080{path}");
            if (code == 0) return output;
            if (until.Elapsed.TotalSeconds > seconds) throw new Xunit.Sdk.XunitException($"GET {path} did not answer: {output}\n{Logs(id)}");
            await Task.Delay(500);
        }
    }

    public static string Container(string id) => Must(Run("ps", "-aq", "--no-trunc", "--filter", $"label={TenantNaming.DeploymentIdLabel}={id}"));
    private static string Address(string id) => Must(Run("inspect", Container(id), "--format", "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}"));
    public static string Logs(string id) => Run("logs", Container(id)).Output;
    public static string RunningImage(string id) => Must(Run("inspect", Container(id), "--format", "{{.Image}}"));

    /// <summary>Whether bytes are anywhere in an image: its configuration, its history or a file of a layer.</summary>
    public static bool ImageContains(string image, string text)
    {
        var tar = Path.GetTempFileName();
        try
        {
            Must(Run("save", "-o", tar, image));
            return BuildSecretSmokeTests.ContainsBytes(tar, Encoding.UTF8.GetBytes(text));
        }
        finally { File.Delete(tar); }
    }

    public string Pull(string image) { Must(Run("pull", image)); _images.Add(image); return image; }

    public async ValueTask DisposeAsync()
    {
        if (App is not null) await App.DisposeAsync();
        if (_runtime is not null) await _runtime.DisposeAsync();
        if (_containers is not null)
        {
            foreach (var c in await _containers.ListManagedContainersAsync(default))
            {
                // Only what this run started: its containers run images of this run's registry.
                if (!Run("inspect", c.ContainerId, "--format", "{{.Config.Image}}").Output.StartsWith(Registry, StringComparison.Ordinal)) continue;
                await _containers.StopContainerAsync(c.DeploymentId, default);
                await _networks.RemoveNetworkAsync(c.DeploymentId, default);
            }
        }
        foreach (var image in _images) Run("rmi", "-f", image);
        Run("rm", "-fv", _web, _registryContainer);
        if (_database is not null) await _database.DisposeAsync();
        _docker?.Dispose();
    }

    // ---- docker ----------------------------------------------------------------------------------------------------------------------

    public static string Must((int Code, string Output) result) => result.Code == 0 ? result.Output.Trim() : throw new Xunit.Sdk.XunitException("docker failed:\n" + string.Join('\n', result.Output.Split('\n').TakeLast(40)));
    public static (int Code, string Output) Run(params string[] args) => RunIn(null, 600, args);

    private static (int Code, string Output) RunIn(string? directory, int seconds, string[] args)
    {
        var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = directory ?? "" };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var (stdout, stderr) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        if (!process.WaitForExit(seconds * 1000)) { process.Kill(true); return (-1, "timed out"); }
        return (process.ExitCode, process.ExitCode == 0 && args[0] is not "logs" ? stdout.Result : stdout.Result + stderr.Result);
    }

    /// <summary>Keeps the warnings and errors of the Runtime Manager, for the message of a failed test.</summary>
    private sealed class Problems<T>(StringBuilder into) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> text)
        {
            if (IsEnabled(level)) lock (into) into.AppendLine($"{level} {typeof(T).Name}: {text(state, ex)} {ex?.GetType().Name} {ex?.Message}");
        }
    }

    /// <summary>The Runtime Manager's health probe, made from the web server's container: a deployment's network is not reachable from a desktop.</summary>
    private sealed class FromTheWebServer(string container) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.Run(() =>
            Run("exec", container, "wget", "-q", "-T", "5", "-O", "/dev/null", request.RequestUri!.ToString()).Code == 0 ? new HttpResponseMessage(HttpStatusCode.OK) : throw new HttpRequestException("no answer"), ct);
    }

    /// <summary>A build container finds this machine's registry by the name the rest uses; everything else goes to Docker as it is.</summary>
    public class BuildHosts : DispatchProxy
    {
        private object _inner = null!;
        private string _host = "";

        public static IDockerClient Wrap(IDockerClient docker, string host) => Create<IDockerClient>(docker, host);

        private static T Create<T>(T inner, string host) where T : class
        {
            var proxy = Create<T, BuildHosts>();
            ((BuildHosts)(object)proxy)._inner = inner;
            ((BuildHosts)(object)proxy)._host = host;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (args?.OfType<CreateContainerParameters>().FirstOrDefault() is { } p && p.Labels?.ContainsKey(ImageBuilder.BuildLabel) == true) p.HostConfig.ExtraHosts = [$"{_host}:host-gateway"];
            try
            {
                var result = method!.Invoke(_inner, args);
                return method.Name == "get_Containers" ? Create((IContainerOperations)result!, _host) : result;
            }
            catch (TargetInvocationException ex) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException!); throw; }
        }
    }
}
