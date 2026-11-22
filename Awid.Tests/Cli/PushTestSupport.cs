using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Awid.Cli.Deploy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Awid.Tests.Cli;

/// <summary>An ordered log of everything that happened across the fake docker and the fake gateway: the order IS the contract of a push.</summary>
public sealed class Timeline
{
    private readonly ConcurrentQueue<string> _events = new();

    public IReadOnlyList<string> Events => [.. _events];

    public void Add(string text) => _events.Enqueue(text);

    public int IndexOf(string prefix, int from = 0)
    {
        var events = Events;
        for (var i = from; i < events.Count; i++) if (events[i].StartsWith(prefix, StringComparison.Ordinal)) return i;
        return -1;
    }

    public int Count(string prefix) => Events.Count(e => e.StartsWith(prefix, StringComparison.Ordinal));
}

/// <summary>What one docker invocation looked like, including what the isolated configuration held AT THAT MOMENT (it is deleted later).</summary>
public sealed record DockerCall(
    IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string?> Environment, string? Stdin, string? ConfigJson, bool ConfigDirectoryExisted, string? ConfigDirectory, UnixFileMode? DirectoryMode, UnixFileMode? FileMode)
{
    public string Verb => Arguments.Count > 0 ? Arguments[0] : "";
}

/// <summary>A scripted docker. Every call is recorded with the environment it ran in; the test decides each answer.</summary>
public sealed class FakeDocker(Timeline timeline) : IDockerRunner
{
    private readonly ConcurrentQueue<DockerCall> _calls = new();

    public IReadOnlyList<DockerCall> Calls => [.. _calls];

    public IEnumerable<DockerCall> Verb(string verb) => Calls.Where(c => c.Verb == verb);

    /// <summary>Decides the answer. May throw or wait on the token to simulate a failure or Ctrl+C. Defaults to a successful docker.</summary>
    public Func<DockerCall, CancellationToken, Task<DockerResult>>? Handler { get; set; }

    /// <summary>The JSON <c>docker inspect --format '{{json .RepoDigests}}'</c> answers.</summary>
    public string RepoDigestsJson { get; set; } = "[]";

    public string ContextJson { get; set; } = """[{"Name":"default","Endpoints":{"docker":{"Host":"unix:///var/run/docker.sock","SkipTLSVerify":false}},"TLSMaterial":{}}]""";

    public async Task<DockerResult> RunAsync(IReadOnlyList<string> arguments, DockerEnvironment environment, TextWriter? stdout, TextWriter? stderr, string? stdin, CancellationToken cancellationToken)
    {
        string? configJson = null, configDirectory = null;
        var existed = false;
        UnixFileMode? directoryMode = null, fileMode = null;
        if (environment.Overrides.TryGetValue("DOCKER_CONFIG", out var directory) && directory is not null)
        {
            configDirectory = directory;
            existed = Directory.Exists(directory);
            var file = Path.Combine(directory, "config.json");
            if (File.Exists(file)) configJson = File.ReadAllText(file);
            if (!OperatingSystem.IsWindows() && existed)
            {
                directoryMode = File.GetUnixFileMode(directory);
                if (File.Exists(file)) fileMode = File.GetUnixFileMode(file);
            }
        }

        var call = new DockerCall(arguments, new Dictionary<string, string?>(environment.Overrides), stdin, configJson, existed, configDirectory, directoryMode, fileMode);
        _calls.Enqueue(call);
        timeline.Add($"docker {string.Join(' ', arguments.Take(2))}");

        if (Handler is not null) return await Handler(call, cancellationToken);
        return call.Verb switch
        {
            "context" => new DockerResult(0, ContextJson, ""),
            "inspect" => new DockerResult(0, RepoDigestsJson, ""),
            _ => new DockerResult(0, "", ""),
        };
    }
}

public sealed record GatewayRequest(string Method, string Path, string? Authorization, bool HasCsrf, string Body);

public sealed record GatewayReply(int Status, string? Body = null, IReadOnlyDictionary<string, string>? Headers = null, TimeSpan? Delay = null);

/// <summary>A scripted Gateway: the registry endpoints and the deployment endpoint the push talks to.</summary>
public sealed class FakeGateway(Timeline timeline) : IAsyncDisposable
{
    private readonly ConcurrentQueue<GatewayRequest> _requests = new();
    private WebApplication? _app;
    private int _issued;

    public Uri BaseUri { get; private set; } = null!;

    public IReadOnlyList<GatewayRequest> Requests => [.. _requests];

    public IEnumerable<GatewayRequest> To(string method, string pathPrefix) => Requests.Where(r => r.Method == method && r.Path.StartsWith(pathPrefix, StringComparison.Ordinal));

    /// <summary>What GET /api/registry answers. Null = 404 (the platform has no credential service).</summary>
    public Func<GatewayReply>? Status { get; set; }

    public Func<GatewayRequest, GatewayReply>? Issue { get; set; }

    public Func<GatewayRequest, GatewayReply>? Revoke { get; set; }

    public string Namespace { get; } = Guid.NewGuid().ToString("D");

    public const string Registry = "awiddeploy.azurecr.io";

    public string Password { get; } = "pw-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

    public List<Guid> IssuedIds { get; } = [];

    public static async Task<FakeGateway> StartAsync(Timeline timeline)
    {
        var gateway = new FakeGateway(timeline);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.Run(gateway.HandleAsync);
        await app.StartAsync();
        gateway._app = app;
        gateway.BaseUri = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        gateway.Status = () => gateway.Json(200, gateway.StatusBody());
        return gateway;
    }

    public string StatusBody(object? activeCredential = null, string access = "beta", bool paused = false) =>
        JsonSerializer.Serialize(new
        {
            registry = Registry, @namespace = Namespace, credentialLifetimeMinutes = 30, access, paused,
            activeCredential, issuance = new { limitPerHour = 6, usedLastHour = 0 },
        });

    public GatewayReply Json(int status, string body, IReadOnlyDictionary<string, string>? headers = null) => new(status, body, headers);

    public GatewayReply Created()
    {
        var id = Guid.NewGuid();
        lock (IssuedIds) IssuedIds.Add(id);
        Interlocked.Increment(ref _issued);
        return new GatewayReply(201, JsonSerializer.Serialize(new
        {
            credentialId = id, registry = Registry, username = $"awid-t-{id:N}", password = Password,
            expiresAt = DateTimeOffset.UtcNow.AddMinutes(30), repositoryPrefix = $"{Registry}/{Namespace}",
        }));
    }

    public static GatewayReply Problem(int status, string code, string title, string? retryAfter = null, object? extra = null)
    {
        var body = new Dictionary<string, object?> { ["status"] = status, ["title"] = title, ["code"] = code };
        if (extra is not null) foreach (var p in extra.GetType().GetProperties()) body[p.Name] = p.GetValue(extra);
        return new GatewayReply(status, JsonSerializer.Serialize(body), retryAfter is null ? null : new Dictionary<string, string> { ["Retry-After"] = retryAfter });
    }

    private async Task HandleAsync(HttpContext context)
    {
        string body;
        using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8)) body = await reader.ReadToEndAsync();
        var request = new GatewayRequest(
            context.Request.Method, context.Request.Path.Value ?? "/", context.Request.Headers.Authorization.ToString() is { Length: > 0 } a ? a : null,
            context.Request.Headers.ContainsKey("X-Awid-Csrf"), body);
        _requests.Enqueue(request);
        timeline.Add($"gateway {request.Method} {request.Path}");

        GatewayReply reply;
        var path = request.Path;
        if (request.Method == "GET" && path == "/api/registry") reply = Status?.Invoke() ?? new GatewayReply(404);
        else if (request.Method == "POST" && path == "/api/registry/credentials") reply = Issue?.Invoke(request) ?? Created();
        else if (request.Method == "DELETE" && path.StartsWith("/api/registry/credentials/", StringComparison.Ordinal)) reply = Revoke?.Invoke(request) ?? new GatewayReply(204);
        else if (request.Method == "POST" && path == "/api/deploy/deployments")
            reply = new GatewayReply(201, JsonSerializer.Serialize(new { deploymentId = "dep-1", name = "app", publicUrl = "https://app.example.test", status = "starting" }));
        else reply = new GatewayReply(404);

        if (reply.Delay is { } delay) await Task.Delay(delay, context.RequestAborted).ContinueWith(_ => { });
        context.Response.StatusCode = reply.Status;
        foreach (var (name, value) in reply.Headers ?? new Dictionary<string, string>()) context.Response.Headers[name] = value;
        if (reply.Body is not null)
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(reply.Body);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
