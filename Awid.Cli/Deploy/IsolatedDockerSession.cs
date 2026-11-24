using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Awid.Cli.Deploy;

/// <summary>
/// The place a short-lived registry credential lives while one <c>docker push</c> runs, and nowhere else.
///
/// <b>Isolated</b> (the normal case): a private temporary directory used as <c>DOCKER_CONFIG</c>, whose <c>config.json</c> holds exactly one <c>auths</c> entry and nothing
/// else (no credential store, no other registry, no user settings). The credential never reaches the user's own docker configuration or an operating-system credential helper,
/// is never on a command line, and disappears with the directory: overwritten, then deleted, when the session is disposed. The directory is created by
/// <c>Directory.CreateTempSubdirectory</c> (mode 0700 on Unix; on Windows the per-user temp folder is not readable by other users) and the file with mode 0600.
///
/// <b>User configuration</b> (only for a TLS Docker endpoint whose certificates live in the user's docker configuration, which a temporary directory would lose): a
/// <c>docker login --password-stdin</c> into the user's configuration, and a <c>docker logout</c> when disposed. The caller warns the user. The password is still never an argument.
///
/// Nothing in this class ever writes the password to output, an exception message or a file name.
/// </summary>
public sealed class IsolatedDockerSession : IAsyncDisposable
{
    public const string DirectoryPrefix = "awid-docker-";

    private readonly string? _directory;
    private readonly Func<Task>? _logout;
    private EventHandler? _onExit;

    private IsolatedDockerSession(string? directory, Func<Task>? logout, DockerEnvironment environment)
    {
        _directory = directory;
        _logout = logout;
        Environment = environment;
    }

    /// <summary>The environment every docker command of the push must run in.</summary>
    public DockerEnvironment Environment { get; }

    /// <summary>The temporary <c>DOCKER_CONFIG</c> directory; null in the user-configuration fallback.</summary>
    public string? ConfigDirectory => _directory;

    /// <summary>Set by <see cref="DisposeAsync"/> when the temporary directory or the logout could not be cleaned up: say so, with where it is. The credential expires on its own.</summary>
    public string? CleanupWarning { get; private set; }

    public static IsolatedDockerSession Create(string registry, string username, string password, DockerEndpoint endpoint, string? temporaryRoot = null)
    {
        var directory = temporaryRoot is null
            ? Directory.CreateTempSubdirectory(DirectoryPrefix).FullName
            : CreateIn(temporaryRoot);
        try
        {
            var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
            var config = JsonSerializer.Serialize(new Dictionary<string, object> { ["auths"] = new Dictionary<string, object> { [registry] = new { auth } } });
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(Path.Combine(directory, "config.json"), options))
            {
                var bytes = Encoding.UTF8.GetBytes(config);
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        catch
        {
            TryDelete(directory);
            throw;
        }

        var overrides = new Dictionary<string, string?> { ["DOCKER_CONFIG"] = directory };
        if (endpoint.Kind == DockerEndpointKind.Pinned)
        {
            overrides["DOCKER_HOST"] = endpoint.Host;
            overrides["DOCKER_CONTEXT"] = null;   // docker would warn about (or refuse) both; the host is already resolved
        }

        var session = new IsolatedDockerSession(directory, null, new DockerEnvironment(overrides));
        // If the process is ending without a normal dispose (SIGTERM/SIGHUP, a crash path that still runs exit handlers), the directory must not outlive it.
        session._onExit = (_, _) => TryDelete(directory);
        AppDomain.CurrentDomain.ProcessExit += session._onExit;
        return session;
    }

    /// <summary>The TLS fallback: log in to the user's own configuration (password on standard input) and log out again at the end.</summary>
    public static async Task<IsolatedDockerSession> CreateInUserConfigAsync(
        IDockerRunner docker, string registry, string username, string password, TextWriter warning, CancellationToken cancellationToken)
    {
        warning.WriteLine("Warning: your Docker endpoint uses TLS certificates from your Docker configuration, so the temporary credential is added to that configuration");
        warning.WriteLine($"         for the push and removed again ('docker logout {registry}'). If the push is interrupted, run that command yourself.");
        var login = await docker.RunAsync(["login", registry, "--username", username, "--password-stdin"], DockerEnvironment.Inherit, null, null, password, cancellationToken);
        if (login.ExitCode != 0) throw new InvalidOperationException($"'docker login' failed (exit {login.ExitCode}).");   // never the output: it could echo the registry's answer
        return new IsolatedDockerSession(null, async () =>
        {
            var logout = await docker.RunAsync(["logout", registry], DockerEnvironment.Inherit, null, null, null, CancellationToken.None);
            if (logout.ExitCode != 0) throw new IOException($"'docker logout {registry}' failed (exit {logout.ExitCode}).");
        }, DockerEnvironment.Inherit);
    }

    public async ValueTask DisposeAsync()
    {
        if (_logout is not null)
        {
            try
            {
                await _logout();
            }
            catch (Exception e)
            {
                CleanupWarning = $"The temporary credential could not be removed from your Docker configuration ({e.Message}). It expires on its own within about 30 minutes; run 'docker logout' for the registry to remove it now.";
            }

            return;
        }

        if (_onExit is not null)
        {
            AppDomain.CurrentDomain.ProcessExit -= _onExit;
            _onExit = null;
        }

        if (_directory is null || !Directory.Exists(_directory)) return;
        var file = Path.Combine(_directory, "config.json");
        try
        {
            // Overwrite first (best effort): a deleted file's blocks can outlive it on some file systems.
            if (File.Exists(file))
            {
                var length = new FileInfo(file).Length;
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None);
                stream.Write(new byte[length], 0, (int)length);
                stream.Flush(true);
            }
        }
        catch (Exception)
        {
            // best effort; the deletion below is what matters
        }

        if (!TryDelete(_directory))
            CleanupWarning = $"The temporary Docker configuration directory could not be deleted: {_directory}. It holds a registry credential that expires within about 30 minutes; delete the directory yourself.";
    }

    /// <summary>Deletes leftovers of earlier pushes that were killed before they could clean up (older than <paramref name="olderThan"/>). Returns how many were removed.</summary>
    public static int SweepStale(TimeSpan olderThan, string? temporaryRoot = null)
    {
        var root = temporaryRoot ?? Path.GetTempPath();
        var removed = 0;
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(root, DirectoryPrefix + "*"))
            {
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) > olderThan && TryDelete(directory)) removed++;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // an unreadable temp folder is not a reason to fail a push
        }

        return removed;
    }

    private static string CreateIn(string root)
    {
        var directory = Path.Combine(root, DirectoryPrefix + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());
        Directory.CreateDirectory(directory);
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return directory;
    }

    private static bool TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return !Directory.Exists(directory);
        }
    }
}
