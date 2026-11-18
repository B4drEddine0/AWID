using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>Raised when a lifecycle request is refused because the host firewall is not verified.</summary>
public sealed class FirewallNotVerifiedException(string reason) : InvalidOperationException($"Host firewall is not verified: {reason}");

/// <summary>Gate in front of every container start: nothing starts unless the firewall verdict is current and good.</summary>
public interface IFirewallGate
{
    Task<FirewallStatusResult> CheckAsync(CancellationToken ct);
}

/// <summary>
/// Reads the verdict of the root-owned firewall verifier. This class used to run <c>iptables-save</c> itself, which needs
/// CAP_NET_ADMIN, compared substrings (so it could not tell order) and looked for <c>ESTABLISHED,RELATED</c> where
/// iptables prints <c>RELATED,ESTABLISHED</c>. It now executes nothing: the Runtime Manager holds no network capability.
///
/// TRUST BOUNDARY: the status file and its directory are written by root (systemd <c>RuntimeDirectory=</c>, mode 0755). The reader
/// refuses a symbolic link, a file or a directory that group or others can write, and checks the mode on the OPEN handle, not on a
/// path it looked at earlier. .NET offers no owner check, so ownership is not verified here: whoever can write that directory is root.
/// </summary>
public sealed class FirewallVerifier(IOptions<RuntimeOptions> options, ILogger<FirewallVerifier> logger, TimeProvider time) : IFirewallGate
{
    private const int MaxStatusBytes = 64 * 1024;
    private const UnixFileMode WritableByOthers = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;

    public async Task<FirewallStatusResult> CheckAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var expected = new FirewallExpectations(opts.FirewallExpectedV4Sha256, opts.FirewallExpectedV6Sha256, opts.FirewallStatusMaxAge);

        string? json = null;
        try
        {
            var info = new FileInfo(opts.FirewallStatusFile);
            if (info.LinkTarget is not null) return new FirewallStatusResult(false, "status file is a symbolic link");

            if (!OperatingSystem.IsWindows())
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(opts.FirewallStatusFile));
                if (directory is not null && Directory.Exists(directory) && (File.GetUnixFileMode(directory) & WritableByOthers) != 0)
                    return new FirewallStatusResult(false, "status directory is writable by group or others");
            }

            if (info.Exists)
            {
                // One open handle: the mode and the size that are checked are those of the file that is read.
                await using var stream = new FileStream(opts.FirewallStatusFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(stream.SafeFileHandle) & WritableByOthers) != 0)
                    return new FirewallStatusResult(false, "status file is writable by group or others");
                if (stream.Length > MaxStatusBytes) return new FirewallStatusResult(false, "status file is implausibly large");
                using var reader = new StreamReader(stream);
                json = await reader.ReadToEndAsync(ct);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FirewallStatusResult(false, $"status file cannot be read ({ex.GetType().Name})");
        }

        string? bootId = null;
        try { bootId = (await File.ReadAllTextAsync(opts.BootIdPath, ct)).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* evaluated as a failure */ }

        return FirewallStatusEvaluator.Evaluate(json, time.GetUtcNow(), bootId, expected);
    }

    /// <summary>Startup check: logs the verdict and returns whether the Runtime Manager may start.</summary>
    public async Task<bool> VerifyAsync(CancellationToken ct)
    {
        var result = await CheckAsync(ct);
        if (result.Ok) logger.LogInformation("Firewall verification is current and good.");
        else logger.LogError("Firewall verification failed: {Reason}", result.Reason);
        return result.Ok;
    }
}
