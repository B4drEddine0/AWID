using Awid.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

internal sealed class FakeGate(bool ok = true, string reason = "firewall is not verified (test verdict)") : IFirewallGate
{
    public bool Ok { get; set; } = ok;
    public int Checks { get; private set; }

    /// <summary>Verdicts handed out first, one per check, before <see cref="Ok"/> applies (a gate that closes between two checks).</summary>
    public Queue<bool> Script { get; } = new();
    public Task<FirewallStatusResult> CheckAsync(CancellationToken ct)
    {
        Checks++;
        var ok = Script.Count > 0 ? Script.Dequeue() : Ok;
        return Task.FromResult(new FirewallStatusResult(ok, ok ? "firewall verified" : reason));
    }
}

/// <summary>A Runtime Manager wired to an in-memory Docker and an in-memory Caddy.</summary>
internal sealed class Rig
{
    public const string CaddyName = "awid-deploy-caddy-1";

    /// <summary>The configured registry, and the user whose namespace the test images live in.</summary>
    public const string Acr = "registry.example.com";
    public const string Owner = "11111111-1111-1111-1111-111111111111";
    public static readonly string Digest = "sha256:" + new string('0', 64);
    public static string Image(string name = "app", string? owner = null, string? digest = null) => $"{Acr}/{owner ?? Owner}/{name}@{digest ?? Digest}";

    public static readonly string A = new('a', 32);
    public static readonly string B = new('b', 32);
    public static readonly string C = new('c', 32);

    /// <summary>Shares its first 8 hex characters (and so its kernel bridge name) with <see cref="A"/>.</summary>
    public static readonly string CollidesWithA = "aaaaaaaa" + new string('1', 24);

    public FakeDocker Docker { get; }
    public FakeCaddy CaddyAdmin { get; }
    public FakeHealthProbe Probe { get; } = new();
    public FakeGate Gate { get; } = new();
    public FakeCredentials Credentials { get; } = new();
    public CapacityManager Capacity { get; }
    public KeyedLocks Locks { get; } = new();
    public DeploymentRegistry Registry { get; } = new();
    public RuntimeOptions Options { get; }
    public NetworkManager Networks { get; }
    public ContainerManager Containers { get; }
    public CaddyClient Caddy { get; }
    public DeploymentService Deployments { get; }
    public RuntimeReconciler Reconciler { get; }
    public DeploymentInventory Inventory { get; }
    public ImageStorage Images { get; }
    public RuntimeDiagnostics Diagnostics { get; }
    public TestClock Time { get; } = new();
    public HealthChecker Health { get; }
    public ImageBuilder Builds { get; }

    /// <summary>
    /// A Runtime Manager on <paramref name="docker"/> and <paramref name="caddy"/> (default: new ones). Passing the SAME Docker and Caddy to a second Rig
    /// models a Runtime Manager restart: Docker and Caddy keep their state, everything else (registry, locks, tombstones) starts empty.
    /// <paramref name="gate"/> replaces the scripted gate for every component (a real verifier with a fake clock).
    /// </summary>
    public Rig(Action<RuntimeOptions>? configure = null, FakeDocker? docker = null, FakeCaddy? caddy = null, IFirewallGate? gate = null)
    {
        Docker = docker ?? new FakeDocker(CaddyName);
        CaddyAdmin = caddy ?? new FakeCaddy();
        var theGate = gate ?? Gate;
        Options = new RuntimeOptions
        {
            CaddyContainerName = CaddyName, HealthCheckStartupGrace = TimeSpan.Zero, HealthCheckFailuresBeforeRestart = 1,
            AcrHostname = Acr,
            CapacityMode = CapacityMode.TestingUnlimited,   // the tests of the capacity policy set limits or switch to Enforced
        };
        configure?.Invoke(Options);
        var options = Microsoft.Extensions.Options.Options.Create(Options);
        Networks = new NetworkManager(Docker.Client, theGate, options, Locks, NullLogger<NetworkManager>.Instance);
        Images = new ImageStorage(Docker.Client, options, Time, NullLogger<ImageStorage>.Instance);
        Containers = new ContainerManager(Docker.Client, Networks, theGate, Credentials, Images, options, NullLogger<ContainerManager>.Instance);
        Capacity = new CapacityManager(Containers, Locks, options, NullLogger<CapacityManager>.Instance);
        Caddy = new CaddyClient(new HandlerFactory(CaddyAdmin), theGate, options, Locks, NullLogger<CaddyClient>.Instance, Time);
        Deployments = new DeploymentService(Containers, Caddy, Registry, Locks, theGate, Capacity, new HandlerFactory(Probe), options, NullLogger<DeploymentService>.Instance);
        Reconciler = new RuntimeReconciler(Containers, Networks, Caddy, Deployments, Registry, Locks, theGate, options, Time, NullLogger<RuntimeReconciler>.Instance);
        Diagnostics = new RuntimeDiagnostics(theGate, Capacity, Containers, Images, Registry, Reconciler, options);
        Builds = new ImageBuilder(Docker.Client, Networks, theGate, Locks, options, NullLogger<ImageBuilder>.Instance);
        Inventory = new DeploymentInventory(Containers, Networks, Caddy, Registry, NullLogger<DeploymentInventory>.Instance, Builds);
        Health = new HealthChecker(new HandlerFactory(Probe), Deployments, Registry, options, NullLogger<HealthChecker>.Instance);
    }

    public static StartRequest Request(string id, string name = "my-app", Action<StartRequestBuilder>? tweak = null)
    {
        var b = new StartRequestBuilder { Id = id, Name = name };
        tweak?.Invoke(b);
        return new StartRequest
        {
            DeploymentId = b.Id,
            DeploymentName = b.Name,
            ImageRef = b.ImageRef ?? Image(),
            OwnerId = b.OwnerId ?? Owner,
            Port = b.Port,
            MemoryMb = b.MemoryMb,
        };
    }

    public sealed class StartRequestBuilder
    {
        public string Id = "";
        public string Name = "";
        public int Port = 8080;
        public int MemoryMb = 256;
        public string? ImageRef;
        public string? OwnerId;
    }

    /// <summary>Docker calls that change something, in order.</summary>
    public IEnumerable<string> Mutations { get { lock (Docker.Sync) return Docker.Calls.Where(c =>
        c.StartsWith("Networks.Create") || c.StartsWith("Networks.Connect") || c.StartsWith("Networks.Disconnect") || c.StartsWith("Networks.Delete")
        || c.StartsWith("Containers.Create") || c.StartsWith("Containers.Start") || c.StartsWith("Containers.Stop") || c.StartsWith("Containers.Remove")).ToList(); } }
}

/// <summary>Collects what a component logs, so a test can assert that a failure was reported at the right level.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
    }
    public int Count(LogLevel level) { lock (Entries) return Entries.Count(e => e.Level == level); }
}

/// <summary>Runs only on Linux (Unix sockets, Unix file modes); skipped, not silently passed, elsewhere.</summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "needs Linux; the Linux CI job and the isolated Linux test container run it.";
    }
}

/// <summary>The registry login of the Runtime Manager, as the tests want it: a fixed login, none (anonymous), or an unusable credential file.</summary>
internal sealed class FakeCredentials : IRegistryCredentialSource
{
    public Docker.DotNet.Models.AuthConfig? Login { get; set; }
    public Exception? Failure { get; set; }
    public int Reads { get; private set; }

    public Task<Docker.DotNet.Models.AuthConfig?> GetAsync(string registryHost, CancellationToken ct)
    {
        Reads++;
        if (Failure is not null) throw Failure;
        return Task.FromResult(Login is null ? null : new Docker.DotNet.Models.AuthConfig { ServerAddress = registryHost, Username = Login.Username, Password = Login.Password });
    }
}

/// <summary>Reads source files of the repository (found relative to the test source file), for the few tests that pin what the source does or never does.</summary>
internal static class RepoSource
{
    public static string Path(string relative, [System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
    {
        var dir = new DirectoryInfo(System.IO.Path.GetDirectoryName(thisFile)!);
        while (dir is not null && !File.Exists(System.IO.Path.Combine(dir.FullName, "Awid.slnx"))) dir = dir.Parent;
        return System.IO.Path.Combine(dir!.FullName, relative);
    }

    /// <summary>The file's code lines (comment lines removed).</summary>
    public static string Code(string relative, [System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        string.Join('\n', File.ReadAllLines(Path(relative, thisFile)).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
}

/// <summary>A clock a test moves by hand.</summary>
internal sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}
