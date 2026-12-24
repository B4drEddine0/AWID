using Awid.Cli.Configuration;

namespace Awid.Cli.Deploy;

/// <summary>
/// Implements all <c>awid deploy</c> subcommands:
/// <c>list</c>, <c>create</c>, <c>status</c>, <c>delete</c>, <c>logs</c>, <c>init</c>, <c>push</c>.
/// </summary>
public sealed partial class DeployCommand(TextWriter output, TextWriter error, CliSettings settings,
    string? workingDirectory = null, IDockerRunner? docker = null, Func<string, string?>? environment = null, string? temporaryRoot = null, PushTiming? timing = null,
    TextReader? input = null, bool? interactive = null)
{
    // Prompts ("which project is this?") need a person: the input is the console unless a test supplies one, and a redirected or absent input is never prompted.
    private readonly TextReader _input = input ?? Console.In;
    private readonly bool _interactive = interactive ?? (input is not null || !Console.IsInputRedirected);
    private readonly bool _customInput = input is not null;

    // The seams of 'awid deploy push': tests supply a fake docker, the process environment, a temp folder and the waiting times.
    private readonly IDockerRunner _docker = docker ?? new ProcessDockerRunner();
    private readonly Func<string, string?> _environment = environment ?? Environment.GetEnvironmentVariable;
    private readonly PushTiming _timing = timing ?? PushTiming.Default;

    // Resolved once; never calls Directory.GetCurrentDirectory() more than once per command run,
    // and can be overridden in tests to avoid mutating the process-global working directory.
    private string Cwd => workingDirectory ?? Directory.GetCurrentDirectory();

    public const string HelpText = """
        awid deploy — manage deployments on the AWID Deploy platform.

        Usage:
          awid deploy list                        List your active deployments
          awid deploy limits                      Show what your plan allows per deployment (memory, CPU, disk) and in all.
                                                  create and push check against it first: above it, nothing is sent
          awid deploy create --name <name>        Deploy a new container
                             --image <image-ref>  Image pinned by digest, in your own namespace of the registry (required):
                                                  <name>@sha256:<digest>, as a push prints it
                             [--port <n>]         Port the container listens on (default 8080)
                             [--memory <mb>]      Memory limit in MB (default 256; at most your plan's)
                             [--cpu <cores>]      CPU limit in cores (default 0.25; at most your plan's)
                             [--env KEY=VALUE]    Set environment variable (repeatable)
                             [--health-path <p>]  HTTP health check path (default /health)
          awid deploy status [<id>]               Show the status of a deployment. Without an id: the deployment named in
                                                  awid.toml in the current directory
          awid deploy logs <id>                   Print recent log output (last 100 lines)
                           [--tail <n>]           Number of lines to show (default 100, max 5000)
          awid deploy restart [<id>]              Restart a deployment (a new container from the same image and settings).
                                                  Without an id: the deployment named in awid.toml in the current directory.
                                                  Also for one that stopped or keeps crashing. Its environment variables are kept.
          awid deploy stop [<id>]                 Stop a deployment WITHOUT deleting it: it stops answering and uses no resources;
                                                  its configuration, environment variables, address and history are kept.
          awid deploy start [<id>]                Start a stopped deployment again from its saved configuration.
                                                  Without an id (stop, start): the deployment named in awid.toml in the current directory.
          awid deploy delete <id>                 Remove a deployment for good (to pause it instead, use stop)
          awid deploy env list|set|remove         Manage a deployment's runtime environment variables (see 'awid deploy env')
          awid deploy domains list|add|verify|remove|suspend|resume   Serve a deployment at your own domain too (see 'awid deploy domains')
          awid deploy init [--name <name>]        Recognise the project in the current directory and write awid.toml, plus a
                                                  Dockerfile and .dockerignore unless it has them. Only creates files.
                           [--image <repo>]       Image repository, only for a platform without its own registry. Leave it out: a push uses the AWID managed registry
                           [--tech <name>]        Choose a technology when AWID cannot decide
                           [--print]              Show what would be written, write nothing
                           [--regenerate]         Refresh generated files you have not edited
                           [--toml-only]          Write only awid.toml
          awid deploy push [--tag <tag>]          Build, push, and deploy using awid.toml: creates the deployment the
                                                  first time, updates the SAME deployment (id and URL) afterwards
                           [--build-arg K=V]      Pass a Docker build argument (repeatable)
                           [--no-cache]           Disable Docker build cache
                           [--build-secret NAME]  Give the build a BuildKit secret read from your environment (repeatable)
                           [--save-source]        Keep the source (encrypted) on AWID after this push, so that changing a build variable in the
                                                  dashboard builds and deploys the image by itself (or save_source = true in awid.toml)
                           [--allow-env-removal]  Allow an [env] section to remove variables it does not list (scripts)
          awid deploy registry status             Show your registry namespace, access and any active push credential
          awid deploy registry revoke             Revoke your active push credential now

        Global options:
          --gateway <url>    Override the gateway URL
          --token <token>    Use this token instead of the stored credential

        The image reference for 'create' must be pinned by digest, come from the AWID managed
        registry and live under your own user ID (the server rejects tags, other registries and
        other users' namespaces). 'awid deploy registry status' shows your image path:
          <your image path>/myapp@sha256:<64 hex digits>

        'awid deploy delete' prints "Deployment deleted." only when the platform has confirmed
        that the deployment is gone (HTTP 204). If the confirmation is still pending (HTTP 202)
        the deployment is shown as 'deleting' and is removed automatically; check it with
        'awid deploy status <id>' or repeat the command.

        'awid deploy push' reads awid.toml in the current directory, builds the Docker image
        for linux/amd64, pushes it to the AWID managed registry, and deploys it. Requires 'docker'
        on PATH. The 'name' in awid.toml identifies the deployment:
          * no deployment of that name yet: the first push creates it;
          * one exists: every later push updates THAT deployment in place. Its id, name and URL
            stay the same; the container is replaced with the new image and settings (a brief
            interruption), and if the new version cannot start or does not pass its health check within 45 seconds the previous one is restored;
          * several have that name: nothing is pushed and nothing is created (delete the extra
            ones first).
        A deployment's name cannot be changed: to use another name, create a new deployment.
        The new settings (port, memory, cpu, disk, health_check_path) come from awid.toml and
        replace the old ones. Environment variables are different, because their values cannot be
        read back: an awid.toml WITH an [env] section (or --env) states the deployment's complete
        set, which replaces the old one (an empty [env] removes them all); an awid.toml WITHOUT
        an [env] section leaves the deployment's variables exactly as they are.

        Build variables are used while the image is built, and only then. When several places set the same
        one, the first of these wins, and the push says so: --build-arg, the dashboard (Build variables),
        [build.args] in awid.toml, the default in the Dockerfile. Nothing is read from a .env file.

        An update can take a minute or more (image pull, restart). If the platform does not answer
        in time or the connection drops, the update may still be running: 'awid deploy push' then
        checks the deployment's status until it is no longer 'updating' and tells you what happened.
        It never sends the same update twice. If it cannot confirm the outcome it says so; do not
        push again until 'awid deploy status' no longer shows 'updating'.

        The push uses a short-lived registry credential (about 30 minutes) that the platform issues
        just for it: it is kept in a temporary Docker configuration that only the push sees (your own
        Docker login and credential helpers are not touched), and is revoked as soon as the push
        is done. Only one such credential can exist at a time; if an earlier push was interrupted,
        'awid deploy registry revoke' removes it.

        Where the platform issues no registry credential ('awid deploy registry status' says so),
        the push uses your own Docker login for the registry instead.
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

        try
        {
            return subcommand switch
            {
                "list" => await ListAsync(rest, ct),
                "limits" => await LimitsAsync(rest, ct),
                "create" => await CreateAsync(rest, ct),
                "status" => await StatusAsync(rest, ct),
                "logs" => await LogsAsync(rest, ct),
                "delete" => await DeleteAsync(rest, ct),
                "restart" => await RestartAsync(rest, ct),
                "stop" => await StopAsync(rest, ct),
                "start" => await StartAsync(rest, ct),
                "init" => await InitAsync(rest, ct),
                "env" => await EnvAsync(rest, ct),
                "domains" => await DomainsAsync(rest, ct),
                "push" => await PushAsync(rest, ct),
                "registry" => await RegistryAsync(rest, ct),
                _ => Usage($"Unknown deploy subcommand '{subcommand}'. Run 'awid deploy --help'."),
            };
        }
        catch (Exception ex) when (IsTransportFailure(ex, subcommand, ct))
        {
            // The last line of defence: whatever a subcommand did not handle itself (a refused connection, a timeout, a connection cut in the middle of the logs, an answer that is
            // not what the platform sends) is a controlled error, never an unhandled exception with a stack trace. Cancellation (Ctrl+C) is NOT caught here: list, status, create, delete, stop, start, restart, push and logs handle it themselves and say what it means; elsewhere it propagates.
            return ReportTransportFailure(subcommand, ex);
        }
    }

    /// <summary>
    /// A failure to talk to the platform: the connection was refused or cut, the request timed out (a TaskCanceledException the caller did not ask for), or the answer could not be
    /// read. NEVER a cancellation requested by the caller (Ctrl+C), which is left to propagate. A stream that breaks in the middle of the logs is an IOException, which counts only there:
    /// elsewhere an IOException is a local file problem, not a transport one.
    /// </summary>
    private static bool IsTransportFailure(Exception ex, string subcommand, CancellationToken ct) =>
        !ct.IsCancellationRequested
        && (ex is HttpRequestException or System.Text.Json.JsonException
            || ex is TaskCanceledException
            || (ex is IOException && subcommand == "logs"));

    /// <summary>
    /// Says plainly what could not be done and - where the outcome is uncertain - that it was NOT repeated and how to find out. Nothing here sends a request again.
    /// </summary>
    private int ReportTransportFailure(string subcommand, Exception ex)
    {
        var reason = ex switch
        {
            TaskCanceledException => "the platform did not answer in time",
            System.Text.Json.JsonException => "the platform's answer could not be read",
            HttpRequestException h => $"could not reach the platform ({h.Message})",
            _ => $"the connection was interrupted ({ex.Message})",
        };

        error.WriteLine($"Error: {char.ToUpperInvariant(reason[0])}{reason[1..]}.");
        switch (subcommand)
        {
            case "create":
                error.WriteLine("The deployment may or may not have been created. It was not created again. Check 'awid deploy list' before trying again.");
                break;
            case "delete":
                error.WriteLine("The deployment may or may not have been deleted. Check 'awid deploy status <id>'; asking again is safe, a delete can be repeated.");
                break;
            case "restart":
                error.WriteLine("The deployment may or may not have been restarted, and it was not restarted again. Check 'awid deploy status <id>' until it no longer shows 'updating'.");
                break;
            case "stop":
                error.WriteLine("The deployment may or may not have been stopped. Check 'awid deploy status <id>'; stopping again is safe.");
                break;
            case "start":
                error.WriteLine("The deployment may or may not have been started, and it was not started again. Check 'awid deploy status <id>' before you start it again.");
                break;
            case "push":
                error.WriteLine("The push was stopped; nothing was sent again. Check 'awid deploy status', then run 'awid deploy push' again: it looks the deployment up by name and updates it instead of creating another.");
                break;
            case "logs":
                error.WriteLine("The log output was interrupted. Run the command again to see the latest lines.");
                break;
            default:
                error.WriteLine("Nothing was changed.");
                break;
        }

        return ExitCodes.Error;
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ReadCancelled();
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    // ---- limits -----------------------------------------------------------------------

    private async Task<int> LimitsAsync(CommandLine command, CancellationToken ct)
    {
        if (!command.TryGetUnknown(out var unknown, "gateway", "token")) return Usage($"Unknown option '--{unknown}'.");
        var client = BuildClient(command);
        if (client is null) return ExitCodes.Error;

        try
        {
            var limits = await client.GetLimitsAsync(ct);
            if (limits is null)
            {
                error.WriteLine("This AWID platform does not report plan limits yet. The dashboard (Plans and billing) shows what your plan includes.");
                return ExitCodes.Error;
            }

            if (limits.Limits is not { } l)
            {
                output.WriteLine($"{limits.Title ?? "No AWID Deploy access"}: {limits.Detail}");
                return ExitCodes.Success;
            }

            output.WriteLine($"Plan: {limits.PlanName ?? limits.Plan ?? "your plan"}");
            output.WriteLine();
            output.WriteLine("Per deployment:");
            output.WriteLine($"  Maximum RAM:  {l.MaxMemoryMb} MB");
            output.WriteLine($"  Maximum CPU:  {PlanLimitCheck.Cpu(l.MaxCpuCores)} CPU");
            output.WriteLine($"  Maximum disk: {l.MaxDiskMb} MB");
            output.WriteLine();
            output.WriteLine("In all:");
            output.WriteLine($"  Running at a time:          {l.MaxActiveDeployments}");
            output.WriteLine($"  Kept (running or stopped):  {l.MaxSavedProjects}");
            output.WriteLine($"  Custom domains:             {l.MaxCustomDomains}");
            output.WriteLine();
            output.WriteLine("A create or push above these is refused and nothing is changed; upgrade in the dashboard (Plans and billing) for more.");
            return ExitCodes.Success;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ReadCancelled();
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    /// <summary>Ctrl+C during a command that only reads (list, status): nothing was or could have been changed.</summary>
    private int ReadCancelled()
    {
        error.WriteLine("Cancelled. Nothing was changed.");
        return ExitCodes.Error;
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
            return Usage("--image is required. Example: --image my-app@sha256:<64 hex digits> (as 'awid deploy push' prints it).");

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

        var client = BuildClient(command, CreateRequestTimeout);
        if (client is null) return ExitCodes.Error;

        if (ct.IsCancellationRequested)
        {
            error.WriteLine("Cancelled before anything was sent. No deployment was created.");
            return ExitCodes.Error;
        }

        try
        {
            // "my-app@sha256:…", as a push prints it: an image in the user's own space of the platform's registry.
            if (!imageRef.Contains('/'))
            {
                if (await client.GetRegistryInfoAsync(ct) is not { Registry.Length: > 0, UserId.Length: > 0 } registry)
                    return Usage("This platform does not say which registry it uses: give the full image reference (<registry>/<namespace>/<name>@sha256:<64 hex digits>).");
                imageRef = $"{registry.Registry}/{registry.UserId}/{imageRef}";
            }

            var request = new CreateDeploymentDto
            {
                Name = name,
                ImageRef = imageRef,
                Port = port,
                MemoryMb = memoryMb,
                CpuCores = cpu,
                HealthCheckPath = healthPath,
                EnvVars = envVars,
            };
            if (await PlanLimitRefusalAsync(client, request, "No deployment was created.", ct) is { } refused) return refused;

            output.WriteLine($"Creating deployment '{name}'...");

            var deployment = await client.CreateAsync(request, ct);

            output.WriteLine();
            output.WriteLine("Deployment created!");
            output.WriteLine($"  ID:     {deployment.DeploymentId}");
            output.WriteLine($"  URL:    {deployment.PublicUrl}");
            output.WriteLine($"  Status: {deployment.Status}");
            output.WriteLine();
            output.WriteLine("The container is starting. Use 'awid deploy status <id>' to check readiness.");
            return ExitCodes.Success;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The request may already have reached the platform, so this never claims that nothing happened - and it is never sent again.
            error.WriteLine($"Interrupted. The request to create '{name}' may already have been sent and may have succeeded; it will not be sent again.");
            error.WriteLine("Check 'awid deploy list' before you try again, so you do not create a second deployment.");
            return ExitCodes.Error;
        }
        catch (DeployException ex)
        {
            return ReportDeployError(ex);
        }
    }

    // ---- status -----------------------------------------------------------------------

    private async Task<int> StatusAsync(CommandLine command, CancellationToken ct)
    {
        var client = BuildClient(command);
        if (client is null) return ExitCodes.Error;

        try
        {
            DeploymentDto? deployment;
            if (command.Positionals.Count > 0)
            {
                var id = command.Positionals[0];
                deployment = await client.GetAsync(id, ct);
                if (deployment is null)
                {
                    error.WriteLine($"Deployment '{id}' not found.");
                    return ExitCodes.Error;
                }
            }
            else
            {
                // No id: the deployment named in awid.toml.
                string name;
                try
                {
                    var toml = AwidToml.TryLoad(Cwd);
                    if (toml is null || string.IsNullOrEmpty(toml.Name))
                        return Usage("Usage: awid deploy status [<deployment-id>]\nWithout an id, run it in a folder with an awid.toml that has a 'name'.");
                    name = toml.Name;
                }
                catch (FormatException ex)
                {
                    error.WriteLine($"Error reading awid.toml: {ex.Message}");
                    return ExitCodes.Error;
                }

                var (single, all) = DeployApiClient.FindByName(await client.ListAsync(ct), name);
                if (all.Count == 0)
                {
                    error.WriteLine($"No deployment named '{name}' (the name in awid.toml). Run 'awid deploy push' to create it, or 'awid deploy list' to see yours.");
                    return ExitCodes.Error;
                }

                if (single is null)
                {
                    ReportAmbiguous(name, all);
                    return ExitCodes.Error;
                }

                // The list says the status; the single read adds the restart count and the last error.
                deployment = await client.GetAsync(single.DeploymentId, ct) ?? single;
            }

            PrintDeployment(deployment);
            return ExitCodes.Success;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ReadCancelled();
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
        // A refused connection, a timeout or an unreadable answer is reported by the dispatch (ReportTransportFailure), the same way for every subcommand.
    }

    private void PrintDeployment(DeploymentDto deployment)
    {
        output.WriteLine($"ID:            {deployment.DeploymentId}");
        output.WriteLine($"Name:          {deployment.Name}");
        output.WriteLine($"URL:           {deployment.PublicUrl}");
        output.WriteLine($"Status:        {deployment.Status}");
        if (Describe(deployment.Status) is { } meaning)
            output.WriteLine($"               {meaning}");
        output.WriteLine($"Created:       {deployment.CreatedAt:u}");
        if (deployment.UpdatedAt is { } updated)
            output.WriteLine($"Updated:       {updated:u}   (last successful update)");
        if (deployment.RestartCount is > 0)
            output.WriteLine($"Restarts:      {deployment.RestartCount}");
        if (deployment.StoppedSince is { } stoppedSince)
            output.WriteLine($"Stopped since: {stoppedSince:u}{(deployment.StoppedBy == "admin" ? "   (by an administrator: only an administrator can start it)" : "")}");
        if (deployment.LastError is { Length: > 0 })
            output.WriteLine($"Last error:    {deployment.LastError}");
    }

    /// <summary>What a status means for the user, where the word alone does not say it.</summary>
    private static string? Describe(string status) => status switch
    {
        "running" => "Running normally.",
        "starting" => "The container is starting and has not passed its health check yet.",
        "updating" => "An update is in progress. Do not push again until this is no longer 'updating'.",
        "failed" => "Not working. See 'Last error' and 'awid deploy logs <id>'. If an update failed, the previous version is restored or being restored.",
        "crashlooping" => "It keeps stopping and is no longer restarted automatically. See 'awid deploy logs <id>', then push a fixed version.",
        "stopping" => "Being stopped (not deleted); this finishes by itself.",
        "stopped" => "Stopped: it still exists and uses no resources. 'awid deploy start' runs it again.",
        "deleting" => "Being deleted.",
        _ => null,
    };

    private void ReportAmbiguous(string name, IReadOnlyList<DeploymentDto> matches)
    {
        error.WriteLine($"{matches.Count} deployments are named '{name}': {string.Join(", ", matches.Select(m => m.DeploymentId))}.");
        error.WriteLine("Nothing was done: with more than one it is not clear which one you mean, and a new one is not created either.");
        error.WriteLine("Use 'awid deploy <command> <id>' for a specific one, and delete the ones you do not need with 'awid deploy delete <id>'.");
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

        if (ct.IsCancellationRequested)
        {
            error.WriteLine("Cancelled before anything was sent. Nothing was deleted.");
            return ExitCodes.Error;
        }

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
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The DELETE may already have reached the platform: say so, and never send it again from here.
            error.WriteLine($"Interrupted. The delete of '{id}' may already have been sent; it will not be sent again.");
            error.WriteLine($"Check 'awid deploy status {id}'. Asking again with 'awid deploy delete {id}' is safe: a delete can be repeated.");
            return ExitCodes.Error;
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    // ---- stop / start (never a delete) ------------------------------------------------------------

    /// <summary>The deployment a stop or a start is for: the id given, or the one named in awid.toml. Null after the problem was reported (<paramref name="exit"/>).</summary>
    private async Task<(string? Id, int Exit)> ResolveTargetAsync(CommandLine command, DeployApiClient client, string verb, CancellationToken ct)
    {
        if (command.Positionals.Count > 0) return (command.Positionals[0], ExitCodes.Success);

        string name;
        try
        {
            var toml = AwidToml.TryLoad(Cwd);
            if (toml is null || string.IsNullOrEmpty(toml.Name))
                return (null, Usage($"Usage: awid deploy {verb} [<deployment-id>]\nWithout an id, run it in a folder with an awid.toml that has a 'name'."));
            name = toml.Name;
        }
        catch (FormatException ex)
        {
            error.WriteLine($"Error reading awid.toml: {ex.Message}");
            return (null, ExitCodes.Error);
        }

        var (single, all) = DeployApiClient.FindByName(await client.ListAsync(ct), name);
        if (all.Count == 0)
        {
            error.WriteLine($"No deployment named '{name}' (the name in awid.toml). Run 'awid deploy list' to see yours.");
            return (null, ExitCodes.Error);
        }
        if (single is null)
        {
            ReportAmbiguous(name, all);
            return (null, ExitCodes.Error);
        }
        return (single.DeploymentId, ExitCodes.Success);
    }

    private async Task<int> StopAsync(CommandLine command, CancellationToken ct)
    {
        // The Runtime Manager stops the container gracefully (up to 10 s) before it removes it: the update's longer wait.
        var client = BuildClient(command, _timing.UpdateRequestTimeout);
        if (client is null) return ExitCodes.Error;

        try
        {
            var (id, exit) = await ResolveTargetAsync(command, client, "stop", ct);
            if (id is null) return exit;

            var current = await client.GetAsync(id, ct);
            if (current is null)
            {
                error.WriteLine($"Error: Deployment '{id}' not found.");
                return ExitCodes.Error;
            }
            if (current.StoppedSince is not null && current.Status == "stopped")
            {
                output.WriteLine($"Deployment '{current.Name}' is already stopped. Run 'awid deploy start {id}' to start it.");
                return ExitCodes.Success;
            }

            output.WriteLine($"Stopping deployment '{current.Name}' ({id}). Nothing is deleted...");
            var (stopped, pending) = await client.StopAsync(id, ct);
            if (pending)
            {
                output.WriteLine("The stop is recorded and is being completed by the platform; the deployment stays stopped.");
                output.WriteLine($"Run 'awid deploy status {id}' to see when it shows 'stopped'.");
                return ExitCodes.Success;
            }
            if (stopped is not null && !string.Equals(stopped.DeploymentId, id, StringComparison.Ordinal))
            {
                error.WriteLine($"The platform answered for a different deployment ({stopped.Name}, {stopped.DeploymentId}) than the one that was stopped ({id}). Check 'awid deploy list'.");
                return ExitCodes.Error;
            }

            output.WriteLine($"Deployment '{current.Name}' stopped.");
            output.WriteLine($"{current.PublicUrl} no longer answers, and the deployment uses no resources. Its configuration, environment variables and address are kept.");
            output.WriteLine($"Run 'awid deploy start {id}' to start it again, or 'awid deploy delete {id}' to remove it for good.");
            return ExitCodes.Success;
        }
        catch (LifecycleNotSupportedException ex)
        {
            error.WriteLine($"Error: {ex.Message} Nothing was changed. (Use 'awid deploy delete' only if you want to remove the deployment for good.)");
            return ExitCodes.Error;
        }
        catch (UpdateOutcomeUnknownException ex)
        {
            error.WriteLine($"No confirmation from the platform: {ex.Message}");
            error.WriteLine("The deployment may or may not have been stopped. Check 'awid deploy status'; stopping again is safe.");
            return ExitCodes.Error;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine("Interrupted. The stop may already have been sent; check 'awid deploy status'. Stopping again is safe.");
            return ExitCodes.Error;
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    private async Task<int> StartAsync(CommandLine command, CancellationToken ct)
    {
        // A start pulls the image and starts and health-checks the container: the update's longer wait.
        var client = BuildClient(command, _timing.UpdateRequestTimeout);
        if (client is null) return ExitCodes.Error;

        try
        {
            var (id, exit) = await ResolveTargetAsync(command, client, "start", ct);
            if (id is null) return exit;

            var current = await client.GetAsync(id, ct);
            if (current is null)
            {
                error.WriteLine($"Error: Deployment '{id}' not found.");
                return ExitCodes.Error;
            }

            output.WriteLine($"Starting deployment '{current.Name}' ({id}) from its saved configuration...");
            var started = await client.StartAsync(id, ct);
            if (!string.Equals(started.DeploymentId, id, StringComparison.Ordinal))
            {
                error.WriteLine($"The platform answered for a different deployment ({started.Name}, {started.DeploymentId}) than the one that was started ({id}). Check 'awid deploy list'.");
                return ExitCodes.Error;
            }

            output.WriteLine($"Deployment '{started.Name}' started.");
            output.WriteLine($"URL: {started.PublicUrl}");
            output.WriteLine($"The container is starting. Run 'awid deploy status {id}' or 'awid deploy logs {id}' to follow it.");
            return ExitCodes.Success;
        }
        catch (LifecycleNotSupportedException ex)
        {
            error.WriteLine($"Error: {ex.Message} Nothing was changed.");
            return ExitCodes.Error;
        }
        catch (UpdateOutcomeUnknownException ex)
        {
            error.WriteLine($"No confirmation from the platform: {ex.Message}");
            error.WriteLine("The start was sent and may still be running. It will NOT be sent again. Check 'awid deploy status' before you start it again.");
            return ExitCodes.Error;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine("Interrupted. The start was already sent and may still be running; it will not be sent again. Check 'awid deploy status'.");
            return ExitCodes.Error;
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    // ---- restart ----------------------------------------------------------------------

    private async Task<int> RestartAsync(CommandLine command, CancellationToken ct)
    {
        // Like an update, a restart replaces the container (the image is already pulled, but the platform still starts and health-checks the new one): it gets the update's longer wait.
        var client = BuildClient(command, _timing.UpdateRequestTimeout);
        if (client is null) return ExitCodes.Error;

        try
        {
            string id;
            if (command.Positionals.Count > 0)
            {
                id = command.Positionals[0];
            }
            else
            {
                // No id: the deployment named in awid.toml.
                string name;
                try
                {
                    var toml = AwidToml.TryLoad(Cwd);
                    if (toml is null || string.IsNullOrEmpty(toml.Name))
                        return Usage("Usage: awid deploy restart [<deployment-id>]\nWithout an id, run it in a folder with an awid.toml that has a 'name'.");
                    name = toml.Name;
                }
                catch (FormatException ex)
                {
                    error.WriteLine($"Error reading awid.toml: {ex.Message}");
                    return ExitCodes.Error;
                }

                var (single, all) = DeployApiClient.FindByName(await client.ListAsync(ct), name);
                if (all.Count == 0)
                {
                    error.WriteLine($"No deployment named '{name}' (the name in awid.toml). Run 'awid deploy push' to create it, or 'awid deploy list' to see yours.");
                    return ExitCodes.Error;
                }

                if (single is null)
                {
                    ReportAmbiguous(name, all);
                    return ExitCodes.Error;
                }

                id = single.DeploymentId;
            }

            output.WriteLine($"Restarting deployment '{id}'...");
            var restarted = await client.RestartAsync(id, ct);

            // The platform must have answered for THE deployment we meant.
            if (!string.Equals(restarted.DeploymentId, id, StringComparison.Ordinal))
            {
                error.WriteLine($"The platform answered for a different deployment ({restarted.Name}, {restarted.DeploymentId}) than the one that was restarted ({id}). Check 'awid deploy list'.");
                return ExitCodes.Error;
            }

            PrintUpdated("Deployment restarted!", restarted);
            output.WriteLine();
            output.WriteLine($"The new container is starting. Run 'awid deploy logs {restarted.DeploymentId}' to tail the logs.");
            return ExitCodes.Success;
        }
        catch (UpdateOutcomeUnknownException ex)
        {
            // Not sent again: the restart may be running, may have finished or may have been rolled back.
            error.WriteLine($"No confirmation from the platform: {ex.Message}");
            error.WriteLine("The restart was sent and may still be running. It will NOT be sent again. Check 'awid deploy status' until it no longer shows 'updating'.");
            return ExitCodes.Error;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine("Interrupted. The restart was already sent and may still be running; it was not stopped and it will not be sent again.");
            error.WriteLine("Check 'awid deploy status' before you restart again.");
            return ExitCodes.Error;
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex BuildArgName = new(@"^[A-Za-z_][A-Za-z0-9_]{0,254}\z");

    /// <summary>
    /// True for a path that is rooted by the rules of ANY platform: <c>/x</c>, <c>\x</c> and <c>\\server\share</c>, or a drive (<c>C:\x</c>, <c>C:x</c>). awid.toml is a portable file, committed
    /// from one operating system and read on another (a Windows developer's <c>C:\...</c> in a Linux CI job): <see cref="Path.IsPathRooted(string)"/> only knows the rules of the machine it runs on,
    /// and on Linux would take <c>C:\Windows\win.ini</c> for an odd relative file name. A <c>dockerfile</c> that is rooted anywhere is never "inside the project folder".
    /// </summary>
    internal static bool IsRootedOnAnyPlatform(string path) =>
        path.StartsWith('/') || path.StartsWith('\\') || (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':');

    /// <summary>Why the build inputs in awid.toml and on the command line cannot be used, or null. Nothing has been built or sent anywhere yet.</summary>
    private string? BuildInputProblem(AwidToml toml, IReadOnlyList<string> buildArgs, bool allowCredentialBuildArgs)
    {
        if (toml.Dockerfile is not null)
        {
            // Relative, inside the project folder, and there: the build context is the project folder, and a path that leaves it would build somebody else's file.
            var full = Path.GetFullPath(Path.Combine(Cwd, toml.Dockerfile));
            var root = Path.GetFullPath(Cwd).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (IsRootedOnAnyPlatform(toml.Dockerfile) || Path.IsPathRooted(toml.Dockerfile) || !full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return $"awid.toml 'dockerfile' must be a path inside the project folder (got '{toml.Dockerfile}').";
            if (!File.Exists(full))
                return $"The Dockerfile named in awid.toml ('{toml.Dockerfile}') does not exist. Create it, fix the path, or remove the 'dockerfile' line to use ./Dockerfile.";
        }

        foreach (var arg in buildArgs)
        {
            var name = arg.Contains('=') ? arg[..arg.IndexOf('=')] : arg;
            if (!BuildArgName.IsMatch(name))
                return $"Build argument name '{name}' is not valid (letters, digits and '_', not starting with a digit).";
            if (allowCredentialBuildArgs || !Init.SecretNames.IsCredentialBuildArg(name)) continue;

            var published = Init.SecretNames.IsPublicBuildPrefix(name)
                ? $"'{name}' starts with a public prefix, so its value would be compiled into the code every visitor downloads. "
                : "";
            return $"Build argument '{name}' looks like a credential. {published}Build arguments are recorded in the image's history, so anyone who can pull the image can read the value.\n" +
                   "  - If the app needs it WHEN IT RUNS: set it as a runtime variable (awid deploy env set), not as a build argument.\n" +
                   $"  - If only the BUILD needs it (a private package registry token): use a build secret (build_secrets = [\"{name}\"] in awid.toml, RUN --mount=type=secret,id={name} in the Dockerfile).\n" +
                   "  - To pass it anyway, add --allow-secret-build-arg (not recommended).";
        }
        return null;
    }

    /// <summary>Why the build secrets cannot be used, or null. Names only: a value is never printed.</summary>
    private string? BuildSecretProblem(AwidToml toml, IReadOnlyList<string> secrets, IReadOnlyList<string> buildArgs)
    {
        if (secrets.Count == 0) return null;
        var argNames = buildArgs.Select(a => a.Contains('=') ? a[..a.IndexOf('=')] : a).ToHashSet(StringComparer.Ordinal);
        var dockerfileText = ReadDockerfile(toml) is { Length: > 0 } read ? read : null;

        foreach (var name in secrets)
        {
            if (!BuildArgName.IsMatch(name)) return $"Build secret name '{name}' is not valid (letters, digits and '_', not starting with a digit).";
            if (argNames.Contains(name)) return $"'{name}' is both a build argument and a build secret. A build argument is recorded in the image history: remove it from [build.args] / --build-arg.";
            if (toml.Env.ContainsKey(name)) return $"'{name}' is both a build secret and an [env] variable. Keep it as one or the other.";
            if (string.IsNullOrEmpty(_environment(name)))
                return $"Build secret '{name}' is not set in this shell, so the build cannot read it. Set it in the environment of the command (for example from your CI's secret store) and run the push again. Nothing was built or sent.";
            if (dockerfileText is not null && !dockerfileText.Contains($"id={name}", StringComparison.Ordinal))
                return $"The Dockerfile never mounts the build secret '{name}'. Add 'RUN --mount=type=secret,id={name} ...' where the build needs it, or remove it from build_secrets. Nothing was built or sent.";
        }
        return null;
    }

    /// <summary>
    /// Warns (never blocks) about files that look like credentials and that the build context would still contain: whatever a <c>COPY . .</c> in the Dockerfile copies ends up in
    /// the image layers. The usual cure is a <c>.dockerignore</c> entry.
    /// </summary>
    private void WarnAboutSecretFilesInContext(AwidToml toml)
    {
        try
        {
            var ignore = Init.DockerIgnore.Load(Cwd, toml.Dockerfile ?? "Dockerfile");
            var files = ignore.SecretFilesInContext(Cwd);
            if (files.Count == 0) return;
            error.WriteLine("Warning: these files look like credentials and are part of the Docker build context (a 'COPY . .' would put them in the image):");
            foreach (var file in files) error.WriteLine($"    {file}");
            error.WriteLine("  Add them to .dockerignore if the image does not need them.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A warning is never worth failing a push for.
        }
    }

    // ---- push -------------------------------------------------------------------------

    /// <summary>
    /// 'awid deploy push', with Ctrl+C (or SIGTERM/SIGHUP) handled: until the deployment request is sent, a cancellation means nothing was deployed, so it ends with one
    /// clear line and exit 1, never an unhandled exception. The temporary registry credential and its directory are already cleaned up by <see cref="RegistryPusher"/>
    /// (in its finally) before the cancellation gets here. Once the request is sent, the create and update paths say what they know themselves.
    /// </summary>
    private async Task<int> PushAsync(CommandLine command, CancellationToken ct)
    {
        try
        {
            return await PushOnceAsync(command, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine("Push cancelled. No deployment was created or changed.");
            return ExitCodes.Error;
        }
    }

    private async Task<int> PushOnceAsync(CommandLine command, CancellationToken ct)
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

        if (toml.Name.Length is < 3 or > 63 || !toml.Name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            return Usage("awid.toml 'name' must be 3-63 characters of a-z, 0-9 and '-' (it is the deployment's name and cannot be changed later).");

        if (toml.Image is { } placeholderImage && placeholderImage.Contains("YOUR_", StringComparison.Ordinal))
            return Usage("awid.toml still has the placeholder image. Remove the 'image' line: the push then uses your namespace in the platform registry by itself.");

        var tag = command.Get("tag") ?? "latest";
        var noCache = command.Has("no-cache");
        // A --build-arg without a value ("NAME") takes it from this shell, as docker's does.
        var commandLineArgs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var arg in command.GetAll("build-arg"))
        {
            var idx = arg.IndexOf('=');
            if (idx >= 0) commandLineArgs[arg[..idx]] = arg[(idx + 1)..];
            else if (_environment(arg) is { } fromShell) commandLineArgs[arg] = fromShell;
        }
        var buildArgs = toml.BuildArgs.Select(kv => $"{kv.Key}={kv.Value}").Concat(command.GetAll("build-arg")).ToList();
        if (BuildInputProblem(toml, buildArgs, command.Has("allow-secret-build-arg")) is { } buildProblem)
        {
            error.WriteLine(buildProblem);
            return ExitCodes.Error;
        }

        // Build SECRETS (a private package registry token, say): never a build argument, never in the image or its history. BuildKit reads each from THIS shell's environment while it builds.
        var buildSecrets = toml.BuildSecrets.Concat(command.GetAll("build-secret")).Distinct(StringComparer.Ordinal).ToList();
        if (BuildSecretProblem(toml, buildSecrets, buildArgs) is { } secretProblem)
        {
            error.WriteLine(secretProblem);
            return ExitCodes.Error;
        }

        // The environment this push states, decided before anything is built: awid.toml's [env] with --env on top.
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

        // Environment variables are sent only when the project says what they are: an awid.toml with an [env] section (even an empty one) or --env on the command line is the
        // deployment's COMPLETE set, which replaces what it has. Without either, nothing is sent and the deployment keeps the variables it already has (a first push has none).
        var sendEnvironment = toml.HasEnvSection || command.GetAll("env").Count > 0;
        var approvedRemovals = new HashSet<string>(StringComparer.Ordinal);
        if (command.GetAll("env").Count > 0)
            error.WriteLine("Note: --env puts values on the command line (shell history, process list). Prefer 'awid deploy env set NAME', which asks for the value without echoing it.");

        var registryClient = BuildRegistryClient(command);
        if (registryClient is null) return ExitCodes.Error;
        IsolatedDockerSession.SweepStale(TimeSpan.FromHours(1), temporaryRoot);

        // ---- preflight: before a long build, find out what would fail afterwards ----------------------------
        RegistryStatus? registryStatus;
        try
        {
            registryStatus = await registryClient.GetStatusAsync(ct);
        }
        catch (RegistryApiException ex)
        {
            error.WriteLine(RegistryPusher.Explain(ex));
            return ExitCodes.Error;
        }

        // The image the push goes to. Normally the platform decides it: no 'image' in awid.toml (or only a short name) means <registry>/<your namespace>/<name>.
        var image = ResolvePushImage(toml.Image, toml.Name, registryStatus);
        if (image is null)
        {
            error.WriteLine("awid.toml has no 'image', and this platform has no AWID registry to choose one. Set image = \"<registry>/<repository>\" in awid.toml.");
            return ExitCodes.Error;
        }

        if (registryStatus is not null && PreflightProblem(image, registryStatus) is { } problem)
        {
            error.WriteLine(problem);
            return ExitCodes.Error;
        }

        var imageWithTag = $"{image}:{tag}";

        // ---- preflight: which deployment is this push for? (Before the build: an ambiguous name or a rejected token should not cost a build.) -------
        var client = BuildClient(command);
        if (client is null) return ExitCodes.Error;

        var (found, existing) = await FindExistingAsync(client, toml.Name, ct);
        if (!found) return ExitCodes.Error;
        if (existing is null)
            output.WriteLine($"No deployment named '{toml.Name}' yet: this push creates it.");
        else
            output.WriteLine($"Deployment '{toml.Name}' exists ({existing.DeploymentId}): this push updates it in place (same id and URL).");
        if (existing?.Status == "updating")
        {
            error.WriteLine($"An update of '{toml.Name}' is already in progress. Nothing was built or pushed.");
            error.WriteLine("Wait until 'awid deploy status' no longer shows 'updating', then push again.");
            return ExitCodes.Error;
        }

        // The plan's limits, before the build: a configuration the platform would refuse should not cost a build and a push. The values sent are awid.toml's, never reduced.
        if (await PlanLimitRefusalAsync(client, new CreateDeploymentDto { Name = toml.Name, ImageRef = "", MemoryMb = toml.MemoryMb, CpuCores = toml.CpuCores, DiskMb = toml.DiskMb },
                "Nothing was built or pushed.", ct) is { } overPlan)
            return overPlan;

        // An [env] section would REMOVE the variables it does not list: said exactly, and only done with explicit consent. Before the build: a refusal should not cost one.
        if (!EnvironmentRemovalAllowed(command, existing, envVars.Keys.ToList(), sendEnvironment, approvedRemovals)) return ExitCodes.Error;

        // ---- the build variables of the dashboard, on top of awid.toml's -------------------------------------
        BuildVariableListDto? dashboardVariables;
        try
        {
            dashboardVariables = existing is null ? null : await client.GetBuildVariablesAsync(existing.DeploymentId, ct);
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: the build variables set in the dashboard could not be read, so nothing was built: {ex.Message}");
            return ExitCodes.Error;
        }

        var inputs = MergeBuildInputs(toml.BuildArgs, commandLineArgs, buildSecrets, dashboardVariables?.Variables ?? [], ReadDockerfile(toml), _environment);
        if (inputs.Problem is not null)
        {
            error.WriteLine(inputs.Problem);
            return ExitCodes.Error;
        }
        foreach (var note in inputs.Notes) output.WriteLine(note);
        buildSecrets = [.. inputs.Secrets];
        buildArgs = [.. inputs.Args.Select(a => $"{a.Key}={a.Value}")];

        // ---- docker build (the user's own Docker environment, unchanged) --------------------------------------
        // --platform linux/amd64: AWID hosts are Linux x86_64; cross-compilation is intentional.
        var registryName = registryStatus is null ? null : ManagedRegistry;
        output.WriteLine(registryName is null ? $"Building {imageWithTag} for linux/amd64..." : $"Building '{toml.Name}' for linux/amd64...");

        WarnAboutSecretFilesInContext(toml);
        var buildArgList = new List<string> { "build", "--platform", "linux/amd64" };
        if (toml.Dockerfile is not null) { buildArgList.Add("-f"); buildArgList.Add(toml.Dockerfile); }
        if (noCache) buildArgList.Add("--no-cache");
        foreach (var secretName in buildSecrets)
        {
            // id=NAME,env=NAME: docker reads the value from its own environment. The value is never on the command line.
            buildArgList.Add("--secret");
            buildArgList.Add($"id={secretName},env={secretName}");
        }
        foreach (var arg in buildArgs)
        {
            // Each --build-arg is two tokens; ArgumentList handles quoting for values with spaces.
            buildArgList.Add("--build-arg");
            buildArgList.Add(arg);
        }

        buildArgList.Add("-t");
        buildArgList.Add(imageWithTag);
        buildArgList.Add(".");

        var build = await _docker.RunAsync(buildArgList, DockerEnvironment.Inherit, output, error, null, ct);
        if (build.ExitCode != 0)
        {
            error.WriteLine($"'docker build' failed (exit {build.ExitCode}).");
            return ExitCodes.Error;
        }

        string imageRef;
        if (registryStatus is null)
        {
            // The platform has no registry credential service (an older deployment): push with the user's own docker login, exactly as before.
            output.WriteLine($"Pushing {imageWithTag}...");
            var legacyPush = await _docker.RunAsync(["push", imageWithTag], DockerEnvironment.Inherit, output, error, null, ct);
            if (legacyPush.ExitCode != 0)
            {
                error.WriteLine($"'docker push' failed (exit {legacyPush.ExitCode}). Check your registry credentials.");
                return ExitCodes.Error;
            }

            output.WriteLine("Resolving image digest...");
            var legacyInspect = await _docker.RunAsync(["inspect", "--format", "{{json .RepoDigests}}", imageWithTag], DockerEnvironment.Inherit, null, error, null, ct);
            var selected = legacyInspect.ExitCode == 0 ? RegistryPusher.SelectDigest(legacyInspect.Stdout, image) : null;
            if (selected is null)
            {
                error.WriteLine("Could not determine a valid image digest after push.");
                error.WriteLine("The registry may not have returned a digest. Try 'docker push' manually and inspect the output.");
                return ExitCodes.Error;
            }

            imageRef = selected;
        }
        else
        {
            var pusher = new RegistryPusher(_docker, registryClient, new DockerEndpointResolver(_docker, _environment), output, error, temporaryRoot);
            var pushed = await pusher.PushAsync(image, imageWithTag, ct);
            if (pushed is null) return ExitCodes.Error;
            imageRef = pushed;
        }

        var imageShown = registryName is null ? imageRef : $"{toml.Name}@{imageRef[(imageRef.IndexOf('@') + 1)..]}";
        output.WriteLine($"  → {imageShown}");
        output.WriteLine();

        // ---- create deployment --------------------------------------------------
        // The decision is made HERE, from what exists now: the build and push took a while, and another push (or a delete) may have happened meanwhile.
        (found, existing) = await FindExistingAsync(client, toml.Name, ct);
        if (!found)
        {
            error.WriteLine($"The image was pushed ({imageShown}); run 'awid deploy push' again to deploy it.");
            return ExitCodes.Error;
        }

        // Variables added (in the dashboard, or by another push) while this one was building are removed by an [env] section too: they need the same consent.
        if (!EnvironmentRemovalAllowed(command, existing, envVars.Keys.ToList(), sendEnvironment, approvedRemovals))
        {
            error.WriteLine($"The image was pushed ({imageShown}); fix awid.toml or pass --allow-env-removal, then run 'awid deploy push' again.");
            return ExitCodes.Error;
        }

        var body = new CreateDeploymentDto
        {
            Name = toml.Name,
            ImageRef = imageRef,
            Port = toml.Port,
            MemoryMb = toml.MemoryMb,
            CpuCores = toml.CpuCores,
            DiskMb = toml.DiskMb,
            HealthCheckPath = toml.HealthCheckPath,
            EnvVars = sendEnvironment ? envVars : null,
            // Names only, so the dashboard can show what the image was built with: the values stay on this machine.
            BuildVariables = new BuildVariablesDto
            {
                Args = [.. buildArgs.Select(a => a.Contains('=') ? a[..a.IndexOf('=')] : a).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                Secrets = [.. buildSecrets.Order(StringComparer.Ordinal)],
            },
            // What the build did not replace for this push only: a --build-arg over a dashboard variable leaves that variable still to be built.
            BuildVariablesRevision = dashboardVariables?.Variables.Any(v => commandLineArgs.ContainsKey(v.Name)) == false ? dashboardVariables.Revision : null,
        };

        if (existing is not null)
        {
            var updateExit = await UpdateExistingAsync(command, client, existing, body, ct);
            if (updateExit == ExitCodes.Success) await SaveSourceAsync(command, toml, existing.DeploymentId, imageRef, inputs, dashboardVariables?.Source is not null, ct);
            return updateExit;
        }

        try
        {
            output.WriteLine($"Deploying '{toml.Name}'...");

            var deployment = await (BuildClient(command, CreateRequestTimeout) ?? client).CreateAsync(body, ct);

            output.WriteLine();
            output.WriteLine("Deployment created!");
            output.WriteLine($"  ID:     {deployment.DeploymentId}");
            output.WriteLine($"  URL:    {deployment.PublicUrl}");
            output.WriteLine($"  Status: {deployment.Status}");
            output.WriteLine();
            output.WriteLine($"The container is starting. Run 'awid deploy logs {deployment.DeploymentId}' to tail the logs.");
            output.WriteLine("Push again after a change: it updates this same deployment (same id and URL).");
            await SaveSourceAsync(command, toml, deployment.DeploymentId, imageRef, inputs, savedBefore: false, ct);
            return ExitCodes.Success;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The request was already sent, so the platform may have created the deployment: not "Push cancelled", which would claim nothing happened.
            error.WriteLine($"Interrupted. The request to create '{body.Name}' was already sent and may have succeeded; it will not be sent again. The image was pushed ({body.Name}@{imageRef[(imageRef.IndexOf('@') + 1)..]}).");
            error.WriteLine("Check 'awid deploy status' before you push again: a push finds the deployment by name and updates it instead of creating a second.");
            return ExitCodes.Error;
        }
        catch (DeployException ex)
        {
            return ReportDeployError(ex);
        }
        catch (Exception ex) when (IsTransportFailure(ex, "push", ct))
        {
            // The platform may have created the deployment before the answer was lost. It is NOT created again from here: a push that finds it by name updates it.
            error.WriteLine($"No confirmation from the platform for the new deployment ({(ex is TaskCanceledException ? "it did not answer in time" : ex is HttpRequestException h ? $"could not reach it: {h.Message}" : "its answer could not be read")}).");
            error.WriteLine($"'{body.Name}' may or may not have been created, and it was not created again. The image was pushed ({body.Name}@{imageRef[(imageRef.IndexOf('@') + 1)..]}).");
            error.WriteLine("Check 'awid deploy status', then run 'awid deploy push' again: it looks the deployment up by name, so it updates one that exists instead of creating a second.");
            return ExitCodes.Error;
        }
    }

    /// <summary>
    /// The user's deployment of this name. (true, null): there is none (a push creates it). (true, d): exactly one. (false, _): several, or the platform could not say (already
    /// reported): the push stops, and in particular does NOT create anything - "I could not look" and "there is none" are different answers.
    /// </summary>
    private async Task<(bool Ok, DeploymentDto? Existing)> FindExistingAsync(DeployApiClient client, string name, CancellationToken ct)
    {
        try
        {
            var (single, all) = DeployApiClient.FindByName(await client.ListAsync(ct), name);
            if (all.Count > 1)
            {
                ReportAmbiguous(name, all);
                return (false, null);
            }

            return (true, single);
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return (false, null);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            error.WriteLine($"Error: could not reach the platform to look for a deployment named '{name}' ({ex.Message}). Nothing was created.");
            return (false, null);
        }
        catch (System.Text.Json.JsonException)
        {
            error.WriteLine($"Error: the platform's list of deployments could not be read, so it is not known whether '{name}' exists. Nothing was created.");
            return (false, null);
        }
    }

    // ---- push: updating the existing deployment ---------------------------------------------------------------------------------------------

    private async Task<int> UpdateExistingAsync(CommandLine command, DeployApiClient lookupClient, DeploymentDto existing, CreateDeploymentDto body, CancellationToken ct)
    {
        // The update itself may take a while (the platform pulls the image and restarts the container): it gets a longer wait than a lookup.
        var updateClient = BuildClient(command, _timing.UpdateRequestTimeout);
        if (updateClient is null) return ExitCodes.Error;

        try
        {
            output.WriteLine($"Updating '{body.Name}' ({existing.DeploymentId})...");

            var updated = await updateClient.UpdateAsync(existing.DeploymentId, body, ct);

            // The platform must have answered for THE deployment we meant: same id, name and URL. Anything else is not reported as a success.
            if (updated.DeploymentId != existing.DeploymentId || updated.Name != body.Name || updated.PublicUrl != existing.PublicUrl)
            {
                error.WriteLine($"The platform answered for a different deployment ({updated.Name}, {updated.DeploymentId}, {updated.PublicUrl}) than the one that was updated ({body.Name}, {existing.DeploymentId}, {existing.PublicUrl}). Check 'awid deploy list'.");
                return ExitCodes.Error;
            }

            PrintUpdated("Deployment updated!", updated);
            output.WriteLine();
            output.WriteLine($"The new version is starting. Run 'awid deploy logs {updated.DeploymentId}' to tail the logs.");
            return ExitCodes.Success;
        }
        catch (UpdateOutcomeUnknownException ex)
        {
            return await ConfirmUpdateAsync(lookupClient, existing, body.Name, ex.Message, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine("Interrupted. The update was already sent and may still be running; it was not stopped and it will not be sent again.");
            error.WriteLine("Check 'awid deploy status' before you push again.");
            return ExitCodes.Error;
        }
        catch (DeployException ex)
        {
            return ReportDeployError(ex);
        }
    }

    /// <summary>A definite refusal by the platform, in its own words. Above the plan, the explanation is printed as it is (what was asked, what the plan allows).</summary>
    private int ReportDeployError(DeployException ex)
    {
        error.WriteLine(ex is PlanLimitExceededException or DeployAccessException ? ex.Message : $"Error: {ex.Message}");
        return ExitCodes.Error;
    }

    /// <summary>
    /// Checks a configuration against what the account's plan allows, as the platform says it, before anything is built, pushed or sent. Returns the exit code when it must stop:
    /// the configuration is above the plan (every excess is named, nothing is reduced), or the account has no AWID Deploy (Free, a payment due, a suspension: the platform's words).
    /// Null: go on. When the limits cannot be read (an older platform, a lookup that failed) it goes on with a note: the platform checks the same rule when the request arrives.
    /// </summary>
    private async Task<int?> PlanLimitRefusalAsync(DeployApiClient client, CreateDeploymentDto body, string nothingDone, CancellationToken ct)
    {
        DeployLimitsDto? limits;
        try
        {
            limits = await client.GetLimitsAsync(ct);
        }
        catch (Exception ex) when (ex is DeployException or HttpRequestException or System.Text.Json.JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            error.WriteLine($"Note: your plan's limits could not be read ({ex.Message}); the platform checks them when the deployment is sent.");
            return null;
        }

        if (limits is null) return null;
        if (limits.Limits is null)
        {
            error.WriteLine($"{limits.Title ?? "AWID Deploy is not available on this account"}: {limits.Detail ?? "AWID Deploy needs an active paid plan."}");
            error.WriteLine(nothingDone);
            return ExitCodes.Error;
        }

        if (PlanLimitCheck.Refusal(body.MemoryMb, body.CpuCores, body.DiskMb, limits) is { } message)
        {
            error.WriteLine(message);
            return ExitCodes.Error;
        }

        return null;
    }

    private void PrintUpdated(string title, DeploymentDto deployment)
    {
        output.WriteLine();
        output.WriteLine(title);
        output.WriteLine($"  ID:     {deployment.DeploymentId}");
        output.WriteLine($"  URL:    {deployment.PublicUrl}");
        output.WriteLine($"  Status: {deployment.Status}");
    }

    /// <summary>
    /// The platform gave no usable answer to the update, so what became of it is not known. The update is NOT sent again (it may be running, may have finished, or may have
    /// been rolled back). Instead the deployment's status is read until it is no longer "updating" and then compared with what it was before: its UpdatedAt moves only when an
    /// update succeeds. A status that is not "updating" and has not moved, for <see cref="PushTiming.Settle"/>, means the update did not take effect (the previous version is
    /// running). If it is still "updating" after <see cref="PushTiming.PollFor"/>, or the platform cannot be reached, the outcome is reported as NOT confirmed.
    /// </summary>
    private async Task<int> ConfirmUpdateAsync(DeployApiClient statusClient, DeploymentDto before, string name, string reason, CancellationToken ct)
    {
        output.WriteLine();
        output.WriteLine($"No confirmation from the platform: {reason}");
        output.WriteLine("The update was sent and may still be running. It will NOT be sent again. Checking the deployment's status...");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan? stableSince = null;
        string? lastShown = null;
        string? lastProblem = null;

        void Show(string line)
        {
            if (line == lastShown) return;
            lastShown = line;
            output.WriteLine(line);
        }

        while (true)
        {
            DeploymentDto? now = null;
            try
            {
                now = await statusClient.GetAsync(before.DeploymentId, ct);
                if (now is null)
                {
                    error.WriteLine($"'{name}' no longer exists: it was deleted while the update was being applied.");
                    return ExitCodes.Error;
                }

                lastProblem = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                error.WriteLine("Stopped waiting. The update may still be running; it will not be sent again. Check 'awid deploy status' before you push again.");
                return ExitCodes.Error;
            }
            catch (DeployException ex)
            {
                // An answer that says no (the token was revoked, rate limited): waiting longer will not change it.
                error.WriteLine($"Error: {ex.Message}");
                error.WriteLine("The outcome of the update is NOT confirmed: it may still be running. Do not push again until 'awid deploy status' no longer shows 'updating'.");
                return ExitCodes.Error;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is System.Text.Json.JsonException)
            {
                lastProblem = ex is System.Text.Json.JsonException ? "the platform's answer could not be read" : $"could not reach the platform ({ex.Message})";
                Show($"  ...{lastProblem}; trying again");
            }

            if (now is not null)
            {
                if (now.UpdatedAt is { } done && done != before.UpdatedAt)
                {
                    PrintUpdated("Update confirmed: the new version was applied.", now);
                    output.WriteLine();
                    output.WriteLine($"Run 'awid deploy logs {now.DeploymentId}' to tail the logs.");
                    return ExitCodes.Success;
                }

                if (now.Status == "updating")
                {
                    stableSince = null;
                    Show("  ...the platform is still applying the update");
                }
                else
                {
                    // Not updating, and nothing completed since: it was rolled back (or never began). Wait a moment, in case the request was still on its way.
                    stableSince ??= clock.Elapsed;
                    if (clock.Elapsed - stableSince.Value >= _timing.Settle)
                    {
                        error.WriteLine();
                        error.WriteLine($"The update did NOT take effect: the previous version of '{name}' is still the one deployed (status: {now.Status}).");
                        if (now.LastError is { Length: > 0 }) error.WriteLine($"  {now.LastError}");
                        error.WriteLine("Look at the message above, fix the problem and run 'awid deploy push' again.");
                        return ExitCodes.Error;
                    }
                }
            }

            if (clock.Elapsed >= _timing.PollFor)
            {
                error.WriteLine();
                error.WriteLine(lastProblem is null
                    ? $"Could not confirm the outcome after {_timing.PollFor.TotalMinutes:0.#} minutes: '{name}' is still being updated."
                    : $"Could not confirm the outcome: {lastProblem}.");
                error.WriteLine("The update may still be running or may have finished. It was not sent again.");
                error.WriteLine("Do NOT push again until the status no longer says 'updating':");
                error.WriteLine("  awid deploy status");
                error.WriteLine("'Updated:' there shows when the last successful update finished.");
                return ExitCodes.Error;
            }

            try { await Task.Delay(_timing.PollInterval, ct); }
            catch (OperationCanceledException)
            {
                error.WriteLine("Stopped waiting. The update may still be running; it will not be sent again. Check 'awid deploy status' before you push again.");
                return ExitCodes.Error;
            }
        }
    }

    // ---- registry ---------------------------------------------------------------------------------

    private async Task<int> RegistryAsync(CommandLine command, CancellationToken ct)
    {
        var action = command.Positionals.Count > 0 ? command.Positionals[0] : null;
        if (action is not ("status" or "revoke")) return Usage("Usage: awid deploy registry status | revoke");

        var client = BuildRegistryClient(command);
        if (client is null) return ExitCodes.Error;

        try
        {
            if (action == "revoke")
            {
                output.WriteLine(await client.RevokeAsync(null, ct) ? "The registry credential was revoked." : "You have no active registry credential.");
                return ExitCodes.Success;
            }

            var status = await client.GetStatusAsync(ct);
            if (status is null)
            {
                output.WriteLine("This platform does not issue registry credentials; 'awid deploy push' uses your own docker login.");
                return ExitCodes.Success;
            }

            output.WriteLine($"Registry:   {ManagedRegistry}");
            output.WriteLine($"Namespace:  {status.Namespace}");
            output.WriteLine($"Image path: {status.Registry}/{status.Namespace}/<name>");
            output.WriteLine($"Access:     {(status.Access == "none" ? "not enabled for your account" : status.Access)}");
            if (status.Paused) output.WriteLine("Pushes are temporarily paused by the platform operator.");
            output.WriteLine(status.ActiveCredential is { } active
                ? $"Credential: {active.State}, id {active.CredentialId}{(active.ExpiresAt is { } when ? $", expires {when.ToLocalTime():HH:mm}" : "")}  (revoke with 'awid deploy registry revoke')"
                : "Credential: none active");
            output.WriteLine($"Requests:   {status.UsedLastHour} of {status.LimitPerHour} in the last hour (each credential lasts about {status.CredentialLifetimeMinutes} minutes)");
            return ExitCodes.Success;
        }
        catch (RegistryApiException ex)
        {
            error.WriteLine(RegistryPusher.Explain(ex));
            return ExitCodes.Error;
        }
    }

    /// <summary>Why a push would fail after the build, found before it: no access, a paused registry, or an image outside the user's own namespace. Null when none applies.</summary>
    /// <summary>
    /// The repository a push goes to. With the platform registry (the normal case) awid.toml needs no 'image' at all: it is <c>&lt;registry&gt;/&lt;namespace&gt;/&lt;name&gt;</c>, and a short
    /// 'image' without a slash ("my-app") names only the last part. A full reference is used as it is (and checked by <see cref="PreflightProblem"/>). Null: nothing to go on.
    /// </summary>
    public static string? ResolvePushImage(string? configured, string name, RegistryStatus? status)
    {
        var value = configured?.Trim();
        if (!string.IsNullOrEmpty(value) && value.Contains('/')) return ManagedImage(value, status) ?? value;
        if (status is null || string.IsNullOrEmpty(status.Registry) || string.IsNullOrEmpty(status.Namespace)) return null;
        var repository = string.IsNullOrEmpty(value) ? name : value;
        return $"{status.Registry}/{status.Namespace}/{repository}".ToLowerInvariant();
    }

    /// <summary>How the platform's registry is named to people. Where it lives is the platform's business.</summary>
    internal const string ManagedRegistry = "AWID managed registry";

    /// <summary>
    /// awid.toml files written for an earlier platform name the registry by the address it had then. With the user's own namespace in it, such an image is the one the push goes to anyway: it is read
    /// as the platform's registry, whatever that is called today. Null: any other image.
    /// </summary>
    private static string? ManagedImage(string image, RegistryStatus? status)
    {
        if (status is null || status.Registry.EndsWith(".azurecr.io", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = image.Split('/', 3);
        return parts.Length == 3 && parts[0].EndsWith(".azurecr.io", StringComparison.OrdinalIgnoreCase) && string.Equals(parts[1], status.Namespace, StringComparison.OrdinalIgnoreCase)
            ? $"{status.Registry}/{status.Namespace}/{parts[2]}"
            : null;
    }

    private string? PreflightProblem(string image, RegistryStatus status)
    {
        // AWID Deploy needs an active Starter, Pro or Business plan: say so before anything is built.
        if (status.Access == "none") return "AWID Deploy needs an active Starter, Pro or Business plan, and this account has none. Choose a plan in the dashboard under Plans and billing.";
        if (status.Access == "payment_due")
            return "The last payment for your AWID plan did not go through, so AWID Deploy is paused for this account. Update your payment method in the dashboard (Plans and billing); access comes back by itself once the payment is confirmed.";
        if (status.Paused) return "Registry access is temporarily paused by the platform operator. Try again later.";

        var parts = image.Split('/');
        if (parts.Length < 3 || parts[^1].Length == 0 || image.Contains('@') || parts[^1].Contains(':'))
            return $"awid.toml 'image' must look like {status.Registry}/{status.Namespace}/<name> (no tag; the tag comes from --tag), or be left out.";
        if (!string.Equals(parts[0], status.Registry, StringComparison.OrdinalIgnoreCase))
            return $"awid.toml 'image' must be in the {ManagedRegistry}. Remove the 'image' line: the push then chooses it by itself.";
        if (!string.Equals(parts[1], status.Namespace, StringComparison.Ordinal))
            return $"awid.toml 'image' must be in your own namespace: {status.Registry}/{status.Namespace}/<name>.";

        if (status.ActiveCredential is { } active)
        {
            error.WriteLine($"Warning: a registry credential is already active (id {active.CredentialId}{(active.ExpiresAt is { } when ? $", expires {when.ToLocalTime():HH:mm}" : "")}).");
            error.WriteLine("The push will be refused while it exists; run 'awid deploy registry revoke' first if you do not want to wait.");
        }

        return null;
    }

    // ---- Shared helpers ---------------------------------------------------------------

    /// <summary>How long a create request may take: a little more than the Gateway's own limit for a create (<c>Gateway:DeployCreateTimeout</c>, 90 seconds by default; a first pull of the image is part of it) and below Cloudflare's 125-second origin limit, so the Gateway's answer, not the CLI's timeout, normally ends it. Tests shorten it through <see cref="PushTiming.RequestTimeout"/>.</summary>
    public static readonly TimeSpan DefaultCreateRequestTimeout = TimeSpan.FromSeconds(110);

    private TimeSpan CreateRequestTimeout => _timing.RequestTimeout ?? DefaultCreateRequestTimeout;

    private DeployApiClient? BuildClient(CommandLine command, TimeSpan? timeout = null) =>
        BuildHttp(command, timeout ?? _timing.RequestTimeout ?? TimeSpan.FromSeconds(30)) is { } http ? new DeployApiClient(http) : null;

    /// <summary>The registry client's HttpClient waits longer than the others: issuing a credential makes several Azure calls (each call bounds itself, issuing to 60 s).</summary>
    private RegistryApiClient? BuildRegistryClient(CommandLine command) =>
        BuildHttp(command, TimeSpan.FromSeconds(90)) is { } http ? new RegistryApiClient(http) : null;

    private HttpClient? BuildHttp(CommandLine command, TimeSpan timeout)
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
            Timeout = timeout,
        };
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    private int Usage(string message)
    {
        error.WriteLine(message);
        error.WriteLine("Run 'awid deploy --help' for usage.");
        return ExitCodes.Usage;
    }
}

/// <summary>
/// How long <c>awid deploy push</c> waits for an update and for its confirmation (tests shorten these).
/// </summary>
/// <param name="UpdateRequestTimeout">How long the update request itself may take: a little more than the Gateway's own limit for an update (<c>Gateway:DeployUpdateTimeout</c>, 90 seconds by default) and below Cloudflare's 125-second origin limit, so that the Gateway's answer, not the CLI's timeout, normally ends it.</param>
/// <param name="PollInterval">The pause between two status reads while the outcome of an update is being confirmed.</param>
/// <param name="PollFor">How long to keep confirming before the outcome is reported as not confirmed.</param>
/// <param name="Settle">How long a deployment must have been neither "updating" nor changed before the update is declared not to have taken effect.</param>
/// <param name="RequestTimeout">How long an ordinary request (list, status, delete, logs; a create has its own, longer limit) may take; null is the production value, 30 seconds. Only tests shorten it.</param>
public sealed record PushTiming(TimeSpan UpdateRequestTimeout, TimeSpan PollInterval, TimeSpan PollFor, TimeSpan Settle, TimeSpan? RequestTimeout = null)
{
    public static PushTiming Default { get; } = new(TimeSpan.FromSeconds(110), TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10));
}
