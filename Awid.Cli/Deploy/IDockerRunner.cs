using System.Diagnostics;
using System.Text;

namespace Awid.Cli.Deploy;

/// <summary>
/// The environment a docker command runs in: the CLI's own environment with these changes. A null value REMOVES the variable (for example
/// <c>DOCKER_CONTEXT</c>, which must not fight a pinned <c>DOCKER_HOST</c>).
/// </summary>
public sealed record DockerEnvironment(IReadOnlyDictionary<string, string?> Overrides)
{
    /// <summary>The user's environment, untouched: how a plain <c>docker build</c> runs.</summary>
    public static DockerEnvironment Inherit { get; } = new(new Dictionary<string, string?>());
}

/// <param name="Stdout">What the command wrote to standard output (the last 256 KB at most).</param>
/// <param name="Stderr">What the command wrote to standard error (the last 256 KB at most). Used to recognise an authentication failure.</param>
public sealed record DockerResult(int ExitCode, string Stdout, string Stderr);

/// <summary>
/// Runs <c>docker</c>. It exists so the push flow can be tested without Docker, and so every docker call states exactly which environment it runs in. A start failure
/// (docker not installed) is a result with exit code -1 and an explanation on stderr, not an exception; cancellation kills the process tree and throws.
/// </summary>
public interface IDockerRunner
{
    /// <param name="stdout">When given, every output line is also written here as it arrives (for the user to watch a build).</param>
    /// <param name="stderr">When given, every error line is also written here as it arrives.</param>
    /// <param name="stdin">Text to feed to standard input and then close (used for <c>--password-stdin</c>, so a secret never appears in an argument list).</param>
    Task<DockerResult> RunAsync(IReadOnlyList<string> arguments, DockerEnvironment environment, TextWriter? stdout, TextWriter? stderr, string? stdin, CancellationToken cancellationToken);
}

/// <summary>The real thing: starts the <c>docker</c> executable found on PATH.</summary>
public sealed class ProcessDockerRunner(string executable = "docker") : IDockerRunner
{
    private const int CaptureLimit = 256 * 1024;

    public async Task<DockerResult> RunAsync(
        IReadOnlyList<string> arguments, DockerEnvironment environment, TextWriter? stdout, TextWriter? stderr, string? stdin, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment.Overrides)
        {
            if (value is null) start.Environment.Remove(name);
            else start.Environment[name] = value;
        }

        var capturedOut = new Capture();
        var capturedErr = new Capture();
        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) { capturedOut.Add(e.Data); stdout?.WriteLine(e.Data); } };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { capturedErr.Add(e.Data); stderr?.WriteLine(e.Data); } };

        try
        {
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            var message = $"Failed to start {executable}: {e.Message}";
            stderr?.WriteLine(message);
            stderr?.WriteLine($"Make sure '{executable}' is on your PATH and Docker Desktop (or Docker Engine) is running.");
            return new DockerResult(-1, "", message);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            if (stdin is not null)
            {
                await process.StandardInput.WriteAsync(stdin.AsMemory(), cancellationToken);
                process.StandardInput.Close();
            }

            await process.WaitForExitAsync(cancellationToken);
            process.WaitForExit();   // flushes the asynchronous output readers
            return new DockerResult(process.ExitCode, capturedOut.ToString(), capturedErr.ToString());
        }
        catch (OperationCanceledException)
        {
            // Do not leave a docker process running after the user pressed Ctrl+C.
            try { process.Kill(entireProcessTree: true); } catch (Exception) { /* best effort: it may already have exited */ }
            throw;
        }
    }

    /// <summary>The tail of a stream, bounded, so a long build log cannot exhaust memory.</summary>
    private sealed class Capture
    {
        private readonly StringBuilder _text = new();

        public void Add(string line)
        {
            lock (_text)
            {
                _text.AppendLine(line);
                if (_text.Length > CaptureLimit * 2) _text.Remove(0, _text.Length - CaptureLimit);
            }
        }

        public override string ToString()
        {
            lock (_text) return _text.ToString();
        }
    }
}
