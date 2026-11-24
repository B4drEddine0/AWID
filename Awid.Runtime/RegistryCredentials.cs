using Docker.DotNet.Models;
using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>Where the registry login for image pulls comes from. Returns null when no login is configured (anonymous pull).</summary>
public interface IRegistryCredentialSource
{
    Task<AuthConfig?> GetAsync(string registryHost, CancellationToken ct);
}

/// <summary>The credential file exists but cannot be used. The message never contains the credential.</summary>
public sealed class RegistryCredentialException(string message) : InvalidOperationException(message);

/// <summary>
/// Reads the registry login from a root-owned file that systemd hands to the service through <c>LoadCredential=</c>
/// (<c>$CREDENTIALS_DIRECTORY/acr-credential</c>, an in-memory file visible to this service only). The operator creates the source file on
/// the VM; nothing in the repository, the configuration, the environment, a log or an exception message holds the secret.
///
/// File format: line 1 = user name, line 2 = secret (a trailing newline is fine; blank lines and extra lines are rejected).
/// The file is read on every pull, so a rotated credential needs no restart. A configured file that cannot be read or is malformed is an
/// ERROR (the pull fails closed); only when no file is configured at all does the pull go out anonymously.
/// </summary>
public sealed class FileRegistryCredentialSource(IOptions<RuntimeOptions> options, ILogger<FileRegistryCredentialSource> logger) : IRegistryCredentialSource
{
    private bool _warnedAnonymous;

    public async Task<AuthConfig?> GetAsync(string registryHost, CancellationToken ct)
    {
        var path = ResolvePath(options.Value);
        if (path is null)
        {
            if (!_warnedAnonymous)
            {
                _warnedAnonymous = true;
                logger.LogWarning("No registry credential is configured (no systemd credential '{Name}' and no Runtime:RegistryCredentialFile): images are pulled anonymously, which only works if the registry allows anonymous pull.", options.Value.RegistryCredentialName);
            }
            return null;
        }

        string text;
        try { text = await File.ReadAllTextAsync(path, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The type of the failure is enough; the path is the only detail, never any content.
            throw new RegistryCredentialException($"The registry credential file {path} cannot be read ({ex.GetType().Name}).");
        }

        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);   // the final newline
        if (lines.Count != 2 || lines[0].Length == 0 || lines[1].Length == 0 || lines.Any(l => l.Any(char.IsControl)))
            throw new RegistryCredentialException($"The registry credential file {path} must contain exactly two non-empty lines: the user name, then the secret.");

        return new AuthConfig { ServerAddress = registryHost, Username = lines[0], Password = lines[1] };
    }

    /// <summary>The credential file to use, or null when none is configured.</summary>
    internal static string? ResolvePath(RuntimeOptions opts)
    {
        if (!string.IsNullOrWhiteSpace(opts.RegistryCredentialFile)) return opts.RegistryCredentialFile;
        var directory = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(opts.RegistryCredentialName)) return null;
        var path = Path.Combine(directory, opts.RegistryCredentialName);
        return File.Exists(path) ? path : null;
    }
}
