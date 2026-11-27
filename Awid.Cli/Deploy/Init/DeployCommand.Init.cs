using Awid.Cli.Deploy.Env;
using Awid.Cli.Deploy.Init;
using Awid.Cli.Deploy.Init.Detection;
using Awid.Cli.Deploy.Init.Templates;

namespace Awid.Cli.Deploy;

/// <summary>
/// <c>awid deploy init</c>: recognises the project in the current folder and writes what a first push needs - <c>awid.toml</c>, and (unless the project has one) a <c>Dockerfile</c> and a
/// <c>.dockerignore</c>. It only ever CREATES files: nothing that exists is overwritten, and nothing is written when the project cannot be told apart from another. It runs nothing from the project.
/// </summary>
public sealed partial class DeployCommand
{
    private static readonly string[] InitOptions = ["name", "image", "tech", "yes", "print", "regenerate", "toml-only", "gateway", "token", "help"];

    private const string DockerfileName = "Dockerfile";
    private const string DockerIgnoreName = ".dockerignore";

    private async Task<int> InitAsync(CommandLine command, CancellationToken ct)
    {
        foreach (var option in command.Options.Keys)
            if (!InitOptions.Contains(option))
                return UsageWith($"Unknown option '--{option}' for 'awid deploy init'.\nUsage: awid deploy init [--name <name>] [--image <repo>] [--tech <name>] [--print] [--regenerate] [--toml-only] [--yes]");

        var cwd = Cwd;
        var tomlPath = Path.Combine(cwd, AwidToml.FileName);
        var tomlExists = File.Exists(tomlPath);

        if (tomlExists && !command.Has("regenerate"))
        {
            error.WriteLine($"awid.toml already exists in this directory: {tomlPath}");
            error.WriteLine("Nothing was changed. To start over, delete awid.toml (and the Dockerfile, if AWID generated it) and run 'awid deploy init' again;");
            error.WriteLine("to regenerate only the Dockerfile and .dockerignore that AWID wrote and you have not edited, run 'awid deploy init --regenerate'.");
            return ExitCodes.Error;
        }

        var name = command.Get("name") ?? Path.GetFileName(cwd).ToLowerInvariant().Replace('_', '-');
        // Sanitize to valid deployment name characters
        name = new string(name.Select(c => char.IsLetterOrDigit(c) || c == '-' ? char.ToLower(c) : '-').ToArray());
        if (name.Length < 3) name = "my-app";
        if (name.Length > 63) name = name[..63].TrimEnd('-');

        // ---- what is this project? ---------------------------------------------------------------------------------------------------------------------------
        if (command.Has("toml-only"))
            return await WriteTomlOnlyAsync(command, name, tomlPath, outcome: null, notes: [], ct);

        DetectionOutcome outcome;
        try
        {
            outcome = DetectionOrchestrator.Detect(cwd, forceTech: command.Get("tech"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"The project folder could not be read: {ex.Message}");
            return ExitCodes.Error;
        }

        foreach (var line in DetectionOrchestrator.Describe(outcome)) output.WriteLine(line);
        output.WriteLine();

        DetectionCandidate? chosen = outcome.Chosen;
        switch (outcome.Status)
        {
            case DetectionStatus.Ambiguous:
                chosen = ChooseInteractively(outcome);
                if (chosen is null)
                {
                    error.WriteLine("Nothing was created: choose a technology with --tech <name>.");
                    return ExitCodes.Usage;
                }
                break;

            case DetectionStatus.NestedProjects:
            case DetectionStatus.Monorepo:
                error.WriteLine("Nothing was created.");
                return ExitCodes.Error;

            case DetectionStatus.NotFound when command.Get("tech") is not null:
                error.WriteLine("Nothing was created.");
                return ExitCodes.Error;
        }

        if (chosen is null || !chosen.Supported)
        {
            // Nothing AWID can generate for: awid.toml alone (what init always wrote), unless the folder already has a Dockerfile to build, and the developer is told what is missing.
            if (tomlExists) { error.WriteLine("Nothing to regenerate for this project."); return ExitCodes.Error; }
            return await WriteTomlOnlyAsync(command, name, tomlPath, outcome, chosen is null ? [] : [chosen.UnsupportedReason ?? "AWID has no generator for this technology yet."], ct);
        }

        // ---- generate --------------------------------------------------------------------------------------------------------------------------------------
        var existingToml = tomlExists ? SafeLoadToml(tomlPath) : null;
        var generator = TryGenerate(chosen, existingToml?.Port ?? 8080);
        if (generator is null) return ExitCodes.Error;

        if (tomlExists) return Regenerate(chosen, generator, outcome);

        var image = await ResolveImageAsync(command, name, ct);
        var dockerfileFacts = outcome.ExistingDockerfile is { } existing ? ReadDockerfileFacts(Path.Combine(cwd, existing)) : null;
        var port = dockerfileFacts is { ExposedPorts.Count: > 0 } ? dockerfileFacts.ExposedPorts[0] : generator.Port;
        var buildArgs = generator.PublicBuildVariables.ToDictionary(v => v, _ => "", StringComparer.Ordinal);

        var settings = new AwidToml.GeneratedSettings(name, image.Reference, port, generator.MemoryMb, generator.CpuCores, generator.HealthPath,
            outcome.ExistingDockerfile is { } df && !string.Equals(df, DockerfileName, StringComparison.Ordinal) ? df : null,
            buildArgs, chosen.Label);
        var tomlText = AwidToml.Template(settings);

        var plan = new List<(string Path, string Content, string Why)>();
        if (outcome.ExistingDockerfile is null)
        {
            plan.Add((DockerfileName, GeneratedFile.WithHeader(generator.Dockerfile, generator.TemplateName, TemplateContext.Version), "the build recipe"));
            if (!File.Exists(Path.Combine(cwd, DockerIgnoreName)))
                plan.Add((DockerIgnoreName, GeneratedFile.WithHeader(generator.DockerIgnore, generator.TemplateName, TemplateContext.Version), "keeps credentials and dependency folders out of the image"));
        }
        plan.Add((AwidToml.FileName, tomlText, "the deployment's settings"));

        if (command.Has("print"))
        {
            foreach (var (path, content, _) in plan)
            {
                output.WriteLine($"----- {path} (not written: --print) -----");
                output.WriteLine(content.TrimEnd('\n'));
                output.WriteLine();
            }
            PrintExplanations(generator, dockerfileFacts, outcome);
            return ExitCodes.Success;
        }

        // Create-only: if any of them appeared in the meantime nothing is overwritten, and what was created is reported.
        var created = new List<string>();
        foreach (var (path, content, _) in plan)
        {
            if (GeneratedFile.TryCreate(Path.Combine(cwd, path), content)) created.Add(path);
            else error.WriteLine($"{path} already exists and was left as it is.");
        }

        output.WriteLine($"Created {string.Join(", ", created)}");
        output.WriteLine();
        output.WriteLine($"  name  = \"{name}\"");
        output.WriteLine($"  image = \"{image.Reference}\"");
        output.WriteLine($"  port  = {port}");
        output.WriteLine();
        PrintExplanations(generator, dockerfileFacts, outcome);
        if (image.Note is not null) output.WriteLine(image.Note);
        PrintRequiredVariables(cwd, generator);
        output.WriteLine("The files are yours: review and edit them. AWID never overwrites them.");
        output.WriteLine();
        output.WriteLine("Next:");
        if (generator.PublicBuildVariables.Count > 0)
            output.WriteLine($"  1. Give the build-time values in awid.toml under [build.args] ({string.Join(", ", generator.PublicBuildVariables)}): they are compiled into the app and visible to its visitors.");
        output.WriteLine("  awid deploy push    # build, push, and deploy (the first push creates it; later pushes update it in place)");
        output.WriteLine("  awid deploy env set NAME    # runtime variables and secrets, after the first push (or in the dashboard)");
        return ExitCodes.Success;
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------------------------------------

    private GeneratedProject? TryGenerate(DetectionCandidate chosen, int port)
    {
        try
        {
            return DockerfileTemplates.Generate(chosen, new TemplateContext(port == 8080 || port <= 0 ? 8080 : port, Cwd));
        }
        catch (TemplateException ex)
        {
            error.WriteLine(ex.Message);
            error.WriteLine("Nothing was created.");
            return null;
        }
    }

    private DetectionCandidate? ChooseInteractively(DetectionOutcome outcome)
    {
        var options = outcome.Candidates.Where(c => c.Supported).ToList();
        if (!_interactive || options.Count == 0) return null;

        output.WriteLine("Which one do you want to deploy?");
        for (var i = 0; i < options.Count; i++) output.WriteLine($"  {i + 1}. {options[i].Label}");
        output.Write("Number (or Enter to stop): ");
        output.Flush();
        var answer = _input.ReadLine()?.Trim();
        return int.TryParse(answer, out var n) && n >= 1 && n <= options.Count ? options[n - 1] : null;
    }

    private static AwidToml? SafeLoadToml(string tomlPath)
    {
        try { return AwidToml.TryLoad(Path.GetDirectoryName(tomlPath)!); }
        catch (FormatException) { return null; }
    }

    private static DockerfileFacts? ReadDockerfileFacts(string path)
    {
        try { return DockerfileFacts.Parse(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The image this deployment's images go to. An explicit <c>--image</c> is used as it is; otherwise the platform is asked (quietly: init works without a login) for the registry and the user's namespace.</summary>
    private async Task<(string Reference, string? Note)> ResolveImageAsync(CommandLine command, string name, CancellationToken ct)
    {
        // Upper case on purpose: the server only accepts lower-case repositories, so a placeholder that was never edited is rejected, not pushed somewhere by accident.
        var placeholder = $"YOUR_REGISTRY.azurecr.io/YOUR_USER_ID/{name}";
        if (command.Get("image") is { } given) return (given, null);

        try
        {
            using var http = BuildQuietHttp(command);
            if (http is not null)
            {
                var info = await new DeployApiClient(http).GetRegistryInfoAsync(ct);
                if (info?.ImagePrefix is { Length: > 0 } prefix) return ($"{prefix}/{name}".ToLowerInvariant(), null);
            }
        }
        catch (Exception ex) when (ex is DeployException or HttpRequestException or System.Text.Json.JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // Not an error: the placeholder below says what to do.
        }

        return (placeholder, "The image in awid.toml is a placeholder: run 'awid login' and 'awid deploy init' again, or replace YOUR_REGISTRY and YOUR_USER_ID with your registry and user id ('awid deploy registry status').");
    }

    /// <summary>An HttpClient for one quick, optional lookup: null (and no message) when there is no gateway or no login, because this call is never required.</summary>
    private HttpClient? BuildQuietHttp(CommandLine command)
    {
        var (gatewayText, _) = settings.ResolveGateway(command.Get("gateway"));
        if (!Uri.TryCreate(gatewayText, UriKind.Absolute, out var gatewayUri)) return null;
        var (token, _) = settings.ResolveToken(command.Get("token"));
        if (token is null) return null;

        var http = new HttpClient { BaseAddress = new Uri(gatewayUri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    /// <summary>awid.toml only (what init always wrote): for a folder AWID has no generator for, or when asked with <c>--toml-only</c>.</summary>
    private async Task<int> WriteTomlOnlyAsync(CommandLine command, string name, string tomlPath, DetectionOutcome? outcome, IReadOnlyList<string> notes, CancellationToken ct)
    {
        var image = await ResolveImageAsync(command, name, ct);
        var dockerfileFacts = outcome?.ExistingDockerfile is { } existing ? ReadDockerfileFacts(Path.Combine(Cwd, existing)) : null;
        string text;
        if (outcome?.Chosen is null && dockerfileFacts is null)
        {
            text = AwidToml.Template(name, image.Reference);   // exactly what 'awid deploy init' wrote before it recognised projects
        }
        else
        {
            var port = dockerfileFacts is { ExposedPorts.Count: > 0 } ? dockerfileFacts.ExposedPorts[0] : 8080;
            text = AwidToml.Template(new AwidToml.GeneratedSettings(name, image.Reference, port, Dockerfile: outcome?.ExistingDockerfile is { } d && !string.Equals(d, DockerfileName, StringComparison.Ordinal) ? d : null, DetectedAs: outcome?.Chosen?.Label));
        }

        if (command.Has("print"))
        {
            output.WriteLine($"----- {AwidToml.FileName} (not written: --print) -----");
            output.WriteLine(text.TrimEnd('\n'));
            return ExitCodes.Success;
        }

        if (!GeneratedFile.TryCreate(tomlPath, text))
        {
            error.WriteLine($"awid.toml already exists in this directory: {tomlPath}");
            return ExitCodes.Error;
        }

        output.WriteLine($"Created {AwidToml.FileName}");
        output.WriteLine();
        output.WriteLine($"  name  = \"{name}\"");
        output.WriteLine($"  image = \"{image.Reference}\"");
        output.WriteLine();
        foreach (var note in notes) output.WriteLine(note);
        if (dockerfileFacts is not null && outcome?.ExistingDockerfile is { } df) ReportDockerfile(df, dockerfileFacts);
        else if (outcome is not null && !command.Has("toml-only")) output.WriteLine("No Dockerfile was generated and there is none in this folder: add one before 'awid deploy push'.");
        if (image.Note is not null) output.WriteLine(image.Note);
        output.WriteLine("Edit awid.toml to configure your deployment, then run:");
        output.WriteLine("  awid deploy push    # build, push, and deploy (the first push creates it; later pushes update it in place)");
        output.WriteLine("  awid deploy status  # the deployment named in awid.toml");
        return ExitCodes.Success;
    }

    private void PrintExplanations(GeneratedProject generator, DockerfileFacts? existing, DetectionOutcome outcome)
    {
        if (outcome.ExistingDockerfile is { } dockerfile)
        {
            output.WriteLine($"Using your existing {dockerfile}; no Dockerfile was generated.");
            if (existing is not null) ReportDockerfile(dockerfile, existing);
        }
        else
        {
            foreach (var line in generator.Explanations) output.WriteLine("  - " + line);
        }

        foreach (var warning in generator.Warnings.Distinct()) output.WriteLine("  ! " + warning);
        output.WriteLine($"  health check: {generator.HealthPath} (must answer with a 2xx status, or an update is rolled back)");
        output.WriteLine();
    }

    private void ReportDockerfile(string name, DockerfileFacts facts)
    {
        if (facts.ExposedPorts.Count == 0) output.WriteLine($"  ! {name} has no EXPOSE line: set 'port' in awid.toml to the port the app listens on.");
        else if (facts.ExposedPorts.Count > 1) output.WriteLine($"  ! {name} exposes several ports ({string.Join(", ", facts.ExposedPorts)}); awid.toml uses {facts.ExposedPorts[0]}. Change 'port' if that is wrong.");
        else output.WriteLine($"  port {facts.ExposedPorts[0]} comes from the EXPOSE line of {name}.");
        if (facts.DeclaresVolume) output.WriteLine($"  ! {name} declares a VOLUME: the platform refuses images that do. Remove it.");
        if (!facts.SetsUser) output.WriteLine($"  ! {name} never sets a non-root USER: the container runs as root (without capabilities). A non-root user is safer and avoids permission surprises.");
    }

    /// <summary>The variable NAMES in the project's example environment file, as a reminder of what the app may need at run time. Values are never read out or shown.</summary>
    private void PrintRequiredVariables(string cwd, GeneratedProject generator)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in new[] { ".env.example", ".env.sample", ".env.template", ".env.dist" })
        {
            var path = Path.Combine(cwd, file);
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length > 256 * 1024) continue;
                foreach (var key in DotEnvFile.Parse(File.ReadAllText(path)).Values.Keys) names.Add(key);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a reminder, never worth failing for */ }
        }

        foreach (var variable in generator.RuntimeVariables) names.Add(variable.Name);
        foreach (var buildVariable in generator.PublicBuildVariables) names.Remove(buildVariable);   // those are build-time values, handled in [build.args]
        if (names.Count == 0) return;

        output.WriteLine($"Your example environment file lists {names.Count} variable(s) the app may need at run time (names only):");
        output.WriteLine("  " + string.Join(", ", names.Take(30)) + (names.Count > 30 ? ", ..." : ""));
        output.WriteLine("Set them once the deployment exists: awid deploy env set NAME   (or from a file: awid deploy env set --from-file .env.production)");
        output.WriteLine();
    }

    // ---- --regenerate ---------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Replaces the Dockerfile and .dockerignore that AWID generated, and only while they are exactly as generated (the developer's edits are never overwritten). awid.toml is never touched.
    /// </summary>
    private int Regenerate(DetectionCandidate chosen, GeneratedProject generator, DetectionOutcome outcome)
    {
        _ = chosen;
        var cwd = Cwd;
        if (outcome.ExistingDockerfile is not null && !GeneratedFile.IsGenerated(File.ReadAllText(Path.Combine(cwd, outcome.ExistingDockerfile))))
        {
            error.WriteLine($"{outcome.ExistingDockerfile} was not written by AWID: it is not touched.");
            return ExitCodes.Error;
        }

        var changed = 0;
        foreach (var (file, body) in new[] { (DockerfileName, generator.Dockerfile), (DockerIgnoreName, generator.DockerIgnore) })
        {
            var path = Path.Combine(cwd, file);
            if (!File.Exists(path)) { output.WriteLine($"{file}: not present; nothing to regenerate (delete awid.toml and run init to create it)."); continue; }
            var current = File.ReadAllText(path);
            if (!GeneratedFile.IsGenerated(current)) { output.WriteLine($"{file}: not generated by AWID; left alone."); continue; }
            if (!GeneratedFile.IsUnmodified(current)) { output.WriteLine($"{file}: you have edited it; left alone."); continue; }

            var next = GeneratedFile.WithHeader(body, generator.TemplateName, TemplateContext.Version);
            if (string.Equals(current.Replace("\r\n", "\n"), next, StringComparison.Ordinal)) { output.WriteLine($"{file}: already up to date."); continue; }
            GeneratedFile.TryReplaceUnmodified(path, next);
            output.WriteLine($"{file}: regenerated.");
            changed++;
        }

        output.WriteLine(changed == 0 ? "Nothing needed to change. awid.toml was not touched." : "awid.toml was not touched.");
        return ExitCodes.Success;
    }
}
