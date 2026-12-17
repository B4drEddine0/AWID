using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>
/// The Runtime Manager's Unix socket API server (<c>/run/awid-runtime/awid-runtime.sock</c>), used by the Deploy API on the same VM.
/// The endpoints themselves are in <see cref="SocketApiEndpoints"/> so they can be exercised over a real socket in tests.
/// </summary>
public sealed class SocketApi(
    DeploymentService deployments,
    ContainerManager containers,
    DeploymentRegistry registry,
    DeploymentInventory inventory,
    RuntimeDiagnostics diagnostics,
    ImageBuilder builder,
    IFirewallGate gate,
    IOptions<RuntimeOptions> options,
    ILogger<SocketApi> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var socketPath = options.Value.RuntimeSocketPath;

        // The socket lives in /run/awid-runtime, created at boot by systemd-tmpfiles (deploy-vm/awid-deploy.tmpfiles.conf) as
        // awid-runtime:awid-deploy 2750: this service is not root and cannot create files directly in /run, the Deploy API's group
        // may enter the directory and connect but not replace the socket, and nobody else may enter it. Refuse to start otherwise.
        var socketDirectory = Path.GetDirectoryName(socketPath);
        if (string.IsNullOrEmpty(socketDirectory) || !Directory.Exists(socketDirectory))
            throw new InvalidOperationException($"Socket directory '{socketDirectory}' does not exist; install deploy-vm/awid-deploy.tmpfiles.conf and run 'systemd-tmpfiles --create'.");
        if (SocketPermissions.DirectoryProblems(socketDirectory) is { Count: > 0 } directoryProblems)
            throw new InvalidOperationException($"Socket directory '{socketDirectory}' has unsafe permissions: {string.Join("; ", directoryProblems)}");

        // Remove stale socket file if it exists
        if (File.Exists(socketPath))
            File.Delete(socketPath);

        // Build a minimal ASP.NET Core host that listens on the Unix socket
        var host = WebApplication.CreateSlimBuilder();
        host.WebHost.ConfigureKestrel(k =>
        {
            k.ListenUnixSocket(socketPath);
        });

        // Suppress host banner output — this is a background service
        host.Logging.ClearProviders();
        host.Logging.AddProvider(new ForwardingLoggerProvider(logger));

        var app = host.Build();
        SocketApiEndpoints.Map(app, deployments, containers, registry, inventory, diagnostics, gate, options, logger);
        BuildApiEndpoints.Map(app, builder, logger);

        await app.StartAsync(stoppingToken);

        // 0660 so the Deploy API (group awid-deploy) can connect. Set in-process, never by a subprocess, and a failure stops the service:
        // a socket with the wrong mode must not be left serving.
        try { SocketPermissions.ApplySocketMode(socketPath); }
        catch
        {
            using var stopWindow = new CancellationTokenSource(TimeSpan.FromSeconds(5));   // bounded: a client holding a request must not hang the failure path
            await app.StopAsync(stopWindow.Token);
            throw;
        }

        logger.LogInformation("Runtime Manager socket API listening on {Socket}", socketPath);

        await app.WaitForShutdownAsync(stoppingToken);
    }

    /// <summary>Forwards log messages from the inner Kestrel host to the outer logger.</summary>
    private sealed class ForwardingLoggerProvider(ILogger outer) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => outer;
        public void Dispose() { }
    }
}

/// <summary>Permissions of the socket directory and the socket (Unix only).</summary>
public static class SocketPermissions
{
    /// <summary>0660: owner and group read/write, others nothing.</summary>
    public const UnixFileMode SocketMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;

    private const UnixFileMode AnyOther = UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>
    /// What is wrong with the directory that holds the socket. Required: no access for others, no write for the group (the Deploy API
    /// must not be able to unlink or replace the socket), and the setgid bit (so the socket's group is the directory's group).
    /// </summary>
    public static IReadOnlyList<string> DirectoryProblems(string directory)
    {
        if (OperatingSystem.IsWindows()) return [];
        var problems = new List<string>();
        var mode = File.GetUnixFileMode(directory);
        if ((mode & AnyOther) != 0) problems.Add("others have access (mode must be 2750)");
        if ((mode & UnixFileMode.GroupWrite) != 0) problems.Add("the group can write to it, so it could replace the socket (mode must be 2750)");
        if ((mode & UnixFileMode.SetGroup) == 0) problems.Add("the setgid bit is missing, so the socket would not inherit the directory's group (mode must be 2750)");
        if ((mode & UnixFileMode.UserExecute) == 0 || (mode & UnixFileMode.UserWrite) == 0) problems.Add("the owner cannot create files in it");
        return problems;
    }

    /// <summary>Sets the socket to 0660 and reads it back; throws when it cannot be set or does not read back as set.</summary>
    public static void ApplySocketMode(string socketPath)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(socketPath, SocketMode);
        var actual = File.GetUnixFileMode(socketPath);
        if ((actual & (UnixFileMode)0x1FF) != SocketMode)
            throw new IOException($"Socket {socketPath} has mode {Convert.ToString((int)(actual & (UnixFileMode)0x1FF), 8)} after setting 660.");
    }
}
