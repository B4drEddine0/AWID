using System.Diagnostics;
using Awid.Cli.Configuration;

namespace Awid.Cli.Deploy;

/// <summary>
/// Implements all <c>awid deploy</c> subcommands:
/// <c>list</c>, <c>create</c>, <c>status</c>, <c>delete</c>, <c>logs</c>, <c>init</c>, <c>push</c>.
/// </summary>
public sealed class DeployCommand(TextWriter output, TextWriter error, CliSettings settings,
    string? workingDirectory = null)
{
    // Resolved once; never calls Directory.GetCurrentDirectory() more than once per command run,
    // and can be overridden in tests to avoid mutating the process-global working directory.
    private string Cwd => workingDirectory ?? Directory.GetCurrentDirectory();

    public const string HelpText = """
        awid deploy — manage deployments on the AWID Deploy platform.

        Usage:
          awid deploy list                        List your active deployments
          awid deploy create --name <name>        Deploy a new container
                             --image <image-ref>  Image pinned by digest, in your own namespace of the registry (required)
                             [--port <n>]         Port the container listens on (default 8080)
                             [--memory <mb>]      Memory limit in MB (default 256)
                             [--cpu <cores>]      CPU limit in cores (default 0.25)
                             [--env KEY=VALUE]    Set environment variable (repeatable)
                             [--health-path <p>]  HTTP health check path (default /health)
          awid deploy status <id>                 Show current status of a deployment
          awid deploy logs <id>                   Print recent log output (last 100 lines)
                           [--tail <n>]           Number of lines to show (default 100, max 5000)
          awid deploy delete <id>                 Stop and remove a deployment
          awid deploy init [--name <name>]        Create an awid.toml in the current directory
                           [--image <repo>]       Image repository base (e.g. myregistry.azurecr.io/<your-user-id>/my-app)
          awid deploy push [--tag <tag>]          Build, push, and deploy using awid.toml
                           [--build-arg K=V]      Pass a Docker build argument (repeatable)
                           [--no-cache]           Disable Docker build cache

        Global options:
          --gateway <url>    Override the gateway URL
          --token <token>    Use this token instead of the stored credential

        The image reference for 'create' must be pinned by digest, come from the platform's
        container registry and live under your own user ID (the server rejects tags, other
        registries and other users' namespaces):
          <registry>.azurecr.io/<your-user-id>/myapp@sha256:<64 hex digits>

        'awid deploy delete' prints "Deployment deleted." only when the platform has confirmed
        that the deployment is gone (HTTP 204). If the confirmation is still pending (HTTP 202)
        the deployment is shown as 'deleting' and is removed automatically; check it with
        'awid deploy status <id>' or repeat the command.

        'awid deploy push' reads awid.toml in the current directory, builds the Docker image
        for linux/amd64, pushes it to the configured registry, and deploys or updates the
        deployment. Requires 'docker' on PATH and a configured registry.
        """;

    public async Task<int> RunAsync(CommandLine command, CancellationToken ct)
    {
        var helpRequested = command.Has("help")
            || (command.Positionals.Count > 0 && command.Positionals[0] is "help");
        if (command.Positionals.Count == 0 || helpRequested)
        {
            output.WriteLine(HelpText);
            return helpRequested ? ExitCodes.Success : ExitCodes.Usage;
        }

        var subcommand = command.Positionals[0];
        var rest = new CommandLine(command.Positionals[1..], command.Options);

        return subcommand switch
        {
            "list" => await ListAsync(rest, ct),
            "create" => await CreateAsync(rest, ct),
            "status" => await StatusAsync(rest, ct),
            "logs" => await LogsAsync(rest, ct),
            "delete" => await DeleteAsync(rest, ct),
            "init" => InitAsync(rest),
            "push" => await PushAsync(rest, ct),
            _ => Usage($"Unknown deploy subcommand '{subcommand}'. Run 'awid deploy --help'."),
        };
    }

    // ---- list -------------------------------------------------------------------------

    private async Task<int> ListAsync(CommandLine command, CancellationToken ct)
    {
        var client = BuildClient(command);
        if (client is null) return ExitCodes.Error;

        try
        {
            var deployments = await client.ListAsync(ct);

            if (deployments.Count == 0)
            {
                output.WriteLine("No deployments found. Run 'awid deploy create' to deploy your first app.");
                return ExitCodes.Success;
            }

            output.WriteLine($"{"ID",-36}  {"NAME",-20}  {"STATUS",-12}  URL");
            output.WriteLine(new string('-', 100));
            foreach (var d in deployments)
            {
                output.WriteLine($"{d.DeploymentId,-36}  {d.Name,-20}  {d.Status,-12}  {d.PublicUrl}");
            }

            return ExitCodes.Success;
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    // ---- create -----------------------------------------------------------------------

    private async Task<int> CreateAsync(CommandLine command, CancellationToken ct)
    {
        if (!command.TryGetUnknown(out var unknown, "name", "image", "port", "memory", "cpu", "env", "health-path", "gateway", "token"))
        {
            return Usage($"Unknown option '--{unknown}'.");
        }

        // Load awid.toml defaults from the working directory (optional).
        AwidToml? toml = null;
        try { toml = AwidToml.TryLoad(Cwd); }
        catch (FormatException ex) { error.WriteLine($"Warning: could not parse awid.toml: {ex.Message}"); }

        var name = command.Get("name") ?? toml?.Name;
        if (string.IsNullOrEmpty(name))
            return Usage("--name is required (or set 'name' in awid.toml). Example: --name my-app");

        if (name.Length is < 3 or > 63 || !name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            return Usage("--name must be 3-63 characters of a-z, 0-9 and '-'.");

        var imageRef = command.Get("image");
        if (string.IsNullOrEmpty(imageRef))
            return Usage("--image is required. Example: --image myregistry.azurecr.io/<your-user-id>/myapp@sha256:<64 hex digits>");

        if (!System.Text.RegularExpressions.Regex.IsMatch(imageRef, @"@sha256:[0-9a-f]{64}\z"))
            return Usage("--image must end with an immutable digest (…@sha256:<64 hex digits>). Tags are not accepted.");

        var port = toml?.Port ?? 8080;
        if (command.Get("port") is { } portText && (!int.TryParse(portText, out port) || port is < 1 or > 65535))
            return Usage("--port must be 1-65535.");

        var memoryMb = toml?.MemoryMb ?? 256;
        if (command.Get("memory") is { } memText && (!int.TryParse(memText, out memoryMb) || memoryMb < 64))
            return Usage("--memory must be at least 64 MB.");

        var cpu = toml?.CpuCores ?? 0.25;
        if (command.Get("cpu") is { } cpuText && (!double.TryParse(cpuText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out cpu) || cpu < 0.1))
            return Usage("--cpu must be at least 0.1 cores.");

        var healthPath = command.Get("health-path") ?? toml?.HealthCheckPath ?? "/health";
        if (!healthPath.StartsWith('/'))
            return Usage("--health-path must start with '/'.");

        // Merge env from toml then CLI overrides
        var envVars = new Dictionary<string, string>(toml?.Env ?? new(), StringComparer.Ordinal);
        foreach (var envEntry in command.GetAll("env"))
        {
            var idx = envEntry.IndexOf('=');
            if (idx <= 0)
                // Do not echo the entry — it may contain the secret value (e.g. --env =secret).
                return Usage("--env values must be in KEY=VALUE format (the key name is missing).");
            envVars[envEntry[..idx]] = envEntry[(idx + 1)..];
        }

        var client = BuildClient(command);
        if (client is null) return ExitCodes.Error;

        try
        {
            output.WriteLine($"Creating deployment '{name}'...");

            var deployment = await client.CreateAsync(new CreateDeploymentDto
            {
                Name = name,
                ImageRef = imageRef,
                Port = port,
                MemoryMb = memoryMb,
                CpuCores = cpu,
                HealthCheckPath = healthPath,
                EnvVars = envVars,
            }, ct);

            output.WriteLine();
            output.WriteLine("Deployment created!");
            output.WriteLine($"  ID:     {deployment.DeploymentId}");
            output.WriteLine($"  URL:    {deployment.PublicUrl}");
            output.WriteLine($"  Status: {deployment.Status}");
            output.WriteLine();
            output.WriteLine("The container is starting. Use 'awid deploy status <id>' to check readiness.");
            return ExitCodes.Success;
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    // ---- status -----------------------------------------------------------------------

    private async Task<int> StatusAsync(CommandLine command, CancellationToken ct)
    {
        if (command.Positionals.Count == 0)
            return Usage("Usage: awid deploy status <deployment-id>");

        var id = command.Positionals[0];
        var client = BuildClient(command);
        if (client is null) return ExitCodes.Error;

        try
        {
            var deployment = await client.GetAsync(id, ct);

            if (deployment is null)
            {
                error.WriteLine($"Deployment '{id}' not found.");
                return ExitCodes.Error;
            }

            output.WriteLine($"ID:            {deployment.DeploymentId}");
            output.WriteLine($"Name:          {deployment.Name}");
            output.WriteLine($"URL:           {deployment.PublicUrl}");
            output.WriteLine($"Status:        {deployment.Status}");
            output.WriteLine($"Created:       {deployment.CreatedAt:u}");
            if (deployment.RestartCount is > 0)
                output.WriteLine($"Restarts:      {deployment.RestartCount}");
            if (deployment.LastError is { Length: > 0 })
                output.WriteLine($"Last error:    {deployment.LastError}");

            return ExitCodes.Success;
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    // ---- logs -------------------------------------------------------------------------

    private async Task<int> LogsAsync(CommandLine command, CancellationToken ct)
    {
        if (command.Positionals.Count == 0)
            return Usage("Usage: awid deploy logs <deployment-id> [--tail <n>]");

        var id = command.Positionals[0];

        var tail = 100;
        if (command.Get("tail") is { } tailText && (!int.TryParse(tailText, out tail) || tail < 1))
            return Usage("--tail must be a positive integer.");

        var client = BuildClient(command);
        if (client is null) return ExitCodes.Error;

        try
        {
            await foreach (var line in client.StreamLogsAsync(id, tail, ct))
            {
                output.WriteLine(line);
            }

            return ExitCodes.Success;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ExitCodes.Success;
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    // ---- delete -----------------------------------------------------------------------

    private async Task<int> DeleteAsync(CommandLine command, CancellationToken ct)
    {
        if (command.Positionals.Count == 0)
            return Usage("Usage: awid deploy delete <deployment-id>");

        var id = command.Positionals[0];
        var client = BuildClient(command);
        if (client is null) return ExitCodes.Error;

        try
        {
            output.WriteLine($"Deleting deployment '{id}'...");
            var outcome = await client.DeleteAsync(id, ct);
            if (outcome == DeleteOutcome.Deleted)
            {
                output.WriteLine("Deployment deleted.");
                return ExitCodes.Success;
            }

            // HTTP 202: the delete is recorded and will be completed, but the platform has NOT confirmed that the deployment is gone.
            output.WriteLine($"Deletion of '{id}' is pending: the platform has recorded it but has not confirmed it yet.");
            output.WriteLine("The deployment is shown as 'deleting' and is removed automatically. Check with:");
            output.WriteLine($"  awid deploy status {id}");
            output.WriteLine("or repeat 'awid deploy delete' to ask again. It is NOT yet deleted.");
            return ExitCodes.Success;   // the request was accepted; the output says plainly that it is not finished
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    // ---- init -------------------------------------------------------------------------

    private int InitAsync(CommandLine command)
    {
        var cwd = Cwd;
        var tomlPath = Path.Combine(cwd, AwidToml.FileName);

        if (File.Exists(tomlPath))
        {
            error.WriteLine($"awid.toml already exists in this directory: {tomlPath}");
            error.WriteLine("Delete it and run 'awid deploy init' again to start fresh.");
            return ExitCodes.Error;
        }

        var name = command.Get("name") ?? Path.GetFileName(cwd).ToLowerInvariant().Replace('_', '-');
        // Sanitize to valid deployment name characters
        name = new string(name.Select(c => char.IsLetterOrDigit(c) || c == '-' ? char.ToLower(c) : '-').ToArray());
        if (name.Length < 3) name = "my-app";

        // Upper case on purpose: the server only accepts lower-case repositories, so a placeholder that was never edited is rejected, not pushed somewhere by accident.
        var image = command.Get("image") ?? $"YOUR_REGISTRY.azurecr.io/YOUR_USER_ID/{name}";

        var template = AwidToml.Template(name, image);
        File.WriteAllText(tomlPath, template);

        output.WriteLine($"Created {AwidToml.FileName}");
        output.WriteLine();
        output.WriteLine($"  name  = \"{name}\"");
        output.WriteLine($"  image = \"{image}\"");
        output.WriteLine();
        output.WriteLine("Edit awid.toml to configure your deployment, then run:");
        output.WriteLine("  awid deploy push    # build, push, and deploy");
        return ExitCodes.Success;
    }

    // ---- push -------------------------------------------------------------------------

    private async Task<int> PushAsync(CommandLine command, CancellationToken ct)
    {
        var cwd = Cwd;

        AwidToml toml;
        try
        {
            var loaded = AwidToml.TryLoad(cwd);
            if (loaded is null)
            {
                error.WriteLine("No awid.toml found in the current directory.");
                error.WriteLine("Run 'awid deploy init' to create one, or run from the project root.");
                return ExitCodes.Error;
            }

            toml = loaded;
        }
        catch (FormatException ex)
        {
            error.WriteLine($"Error reading awid.toml: {ex.Message}");
            return ExitCodes.Error;
        }

        if (string.IsNullOrEmpty(toml.Name))
            return Usage("awid.toml is missing 'name'. Add: name = \"my-app\"");

        if (string.IsNullOrEmpty(toml.Image))
            return Usage("awid.toml is missing 'image'. Add: image = \"myregistry.azurecr.io/<your-user-id>/your-app\"");

        if (toml.Image.Contains("YOUR_", StringComparison.Ordinal))
            return Usage("awid.toml still has the placeholder image. Set image = \"<registry>.azurecr.io/<your-user-id>/<name>\" (the platform registry, your own user ID).");

        var tag = command.Get("tag") ?? "latest";
        var noCache = command.Has("no-cache");
        var buildArgs = command.GetAll("build-arg");

        var imageWithTag = $"{toml.Image}:{tag}";

        // ---- docker build -------------------------------------------------------
        // --platform linux/amd64: AWID hosts are Linux x86_64; cross-compilation is intentional.
        output.WriteLine($"Building {imageWithTag} for linux/amd64...");

        var buildArgList = new List<string> { "build", "--platform", "linux/amd64" };
        if (noCache) buildArgList.Add("--no-cache");
        foreach (var arg in buildArgs)
        {
            // Each --build-arg is two tokens; ArgumentList handles quoting for values with spaces.
            buildArgList.Add("--build-arg");
            buildArgList.Add(arg);
        }

        buildArgList.Add("-t");
        buildArgList.Add(imageWithTag);
        buildArgList.Add(".");

        var buildExit = await RunDockerAsync(buildArgList, output, error, ct);
        if (buildExit != 0)
        {
            error.WriteLine($"'docker build' failed (exit {buildExit}).");
            return ExitCodes.Error;
        }

        // ---- docker push --------------------------------------------------------
        output.WriteLine($"Pushing {imageWithTag}...");
        var pushExit = await RunDockerAsync(["push", imageWithTag], output, error, ct);
        if (pushExit != 0)
        {
            error.WriteLine($"'docker push' failed (exit {pushExit}). Check your registry credentials.");
            return ExitCodes.Error;
        }

        // ---- capture digest via docker inspect ----------------------------------
        // docker inspect --format '{{index .RepoDigests 0}}' returns the full digest reference,
        // e.g. myregistry.azurecr.io/<user-id>/my-app@sha256:<64 hex chars>. Returns "<no value>" if no digest.
        output.WriteLine("Resolving image digest...");
        var (digestExit, digestOutput) = await CaptureDockerAsync(
            ["inspect", "--format", "{{index .RepoDigests 0}}", imageWithTag], ct);

        var rawDigest = digestOutput.Trim();

        // Validate: must be <registry>/<path>@sha256:<64 hex chars>
        if (digestExit != 0 || !IsValidImageDigest(rawDigest))
        {
            error.WriteLine("Could not determine a valid image digest after push.");
            if (!string.IsNullOrEmpty(rawDigest) && rawDigest != "<no value>")
                error.WriteLine($"docker inspect returned: {rawDigest}");
            else
                error.WriteLine("The registry may not have returned a digest. Try 'docker push' manually and inspect the output.");
            return ExitCodes.Error;
        }

        var imageRef = rawDigest;
        output.WriteLine($"  → {imageRef}");
        output.WriteLine();

        // ---- create deployment --------------------------------------------------
        // Merge env from toml then CLI --env overrides
        var envVars = new Dictionary<string, string>(toml.Env, StringComparer.Ordinal);
        foreach (var envEntry in command.GetAll("env"))
        {
            var idx = envEntry.IndexOf('=');
            if (idx <= 0)
            {
                // Do not echo the entry — it may contain the secret value.
                error.WriteLine("--env values must be in KEY=VALUE format (the key name is missing).");
                return ExitCodes.Error;
            }

            envVars[envEntry[..idx]] = envEntry[(idx + 1)..];
        }

        var client = BuildClient(command);
        if (client is null) return ExitCodes.Error;

        try
        {
            output.WriteLine($"Deploying '{toml.Name}'...");

            var deployment = await client.CreateAsync(new CreateDeploymentDto
            {
                Name = toml.Name,
                ImageRef = imageRef,
                Port = toml.Port,
                MemoryMb = toml.MemoryMb,
                CpuCores = toml.CpuCores,
                DiskMb = toml.DiskMb,
                HealthCheckPath = toml.HealthCheckPath,
                EnvVars = envVars,
            }, ct);

            output.WriteLine();
            output.WriteLine("Deployment created!");
            output.WriteLine($"  ID:     {deployment.DeploymentId}");
            output.WriteLine($"  URL:    {deployment.PublicUrl}");
            output.WriteLine($"  Status: {deployment.Status}");
            output.WriteLine();
            output.WriteLine($"The container is starting. Run 'awid deploy logs {deployment.DeploymentId}' to tail the logs.");
            return ExitCodes.Success;
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    // ---- Docker helpers ---------------------------------------------------------------

    /// <summary>
    /// Returns true if <paramref name="ref"/> looks like a valid pinned image reference,
    /// i.e. something@sha256:&lt;64 hex chars&gt;.
    /// </summary>
    private static bool IsValidImageDigest(string @ref) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            @ref, @"^[^@]+@sha256:[0-9a-f]{64}$",
            System.Text.RegularExpressions.RegexOptions.None);

    private static async Task<int> RunDockerAsync(IEnumerable<string> arguments, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo("docker")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };

        foreach (var arg in arguments)
            process.StartInfo.ArgumentList.Add(arg);

        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.WriteLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.WriteLine(e.Data); };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            process.Dispose();
            stderr.WriteLine($"Failed to start docker: {ex.Message}");
            stderr.WriteLine("Make sure 'docker' is on your PATH and Docker Desktop (or Docker Engine) is running.");
            return -1;
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(ct);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            // Kill the process so it doesn't linger after the user presses Ctrl+C.
            try { process.Kill(entireProcessTree: true); } catch { /* best-effort */ }
            throw;
        }
        finally
        {
            process.Dispose();
        }
    }

    private static async Task<(int ExitCode, string Output)> CaptureDockerAsync(IEnumerable<string> arguments, CancellationToken ct)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo("docker")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };

        foreach (var arg in arguments)
            process.StartInfo.ArgumentList.Add(arg);

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            process.Dispose();
            return (-1, ex.Message);
        }

        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await outputTask);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best-effort */ }
            throw;
        }
        finally
        {
            process.Dispose();
        }
    }

    // ---- Shared helpers ---------------------------------------------------------------

    private DeployApiClient? BuildClient(CommandLine command)
    {
        var (gatewayText, _) = settings.ResolveGateway(command.Get("gateway"));
        if (!Uri.TryCreate(gatewayText, UriKind.Absolute, out var gatewayUri))
        {
            error.WriteLine($"Invalid gateway URL '{gatewayText}'.");
            return null;
        }

        var (token, _) = settings.ResolveToken(command.Get("token"));
        if (token is null)
        {
            error.WriteLine("Not logged in. Run 'awid login' first, or use --token <token>.");
            return null;
        }

        var http = new HttpClient
        {
            BaseAddress = new Uri(gatewayUri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(30),
        };
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        return new DeployApiClient(http);
    }

    private int Usage(string message)
    {
        error.WriteLine(message);
        error.WriteLine("Run 'awid deploy --help' for usage.");
        return ExitCodes.Usage;
    }
}
