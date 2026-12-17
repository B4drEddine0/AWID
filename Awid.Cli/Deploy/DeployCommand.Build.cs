namespace Awid.Cli.Deploy;

/// <summary>Build variables managed in the dashboard, and the saved source that lets the platform rebuild the image when one of them changes.</summary>
public sealed partial class DeployCommand
{
    /// <summary>What a build gets, from every place that can name a build variable, with what the developer should know about it.</summary>
    /// <param name="Args">Every build argument, as <c>docker build</c> gets it.</param>
    /// <param name="Secrets">Names of the build secrets read from this shell.</param>
    /// <param name="OwnArgs">The arguments that did not come from the dashboard.</param>
    /// <param name="Notes">Said before the build: which source won where two name the same variable.</param>
    /// <param name="Problem">Why the build cannot run.</param>
    public sealed record BuildInputs(IReadOnlyDictionary<string, string> Args, IReadOnlyList<string> Secrets, IReadOnlyDictionary<string, string> OwnArgs, IReadOnlyList<string> Notes, string? Problem);

    /// <summary>
    /// The one order of precedence, strongest first: <c>--build-arg</c>, the dashboard's build variables, awid.toml <c>[build.args]</c>, the Dockerfile's own default. Nothing is overridden
    /// silently. A secret's value never leaves the platform, so a build on this machine that needs one reads it from this shell.
    /// </summary>
    public static BuildInputs MergeBuildInputs(
        IReadOnlyDictionary<string, string> tomlArgs, IReadOnlyDictionary<string, string> commandLineArgs, IReadOnlyList<string> secrets, IReadOnlyList<BuildVariableDto> dashboard,
        string dockerfile, Func<string, string?> environment)
    {
        var args = new Dictionary<string, string>(tomlArgs, StringComparer.Ordinal);
        var notes = new List<string>();
        var allSecrets = secrets.ToList();
        var used = new List<string>();

        foreach (var variable in dashboard.Where(v => !v.Secret))
        {
            if (secrets.Contains(variable.Name)) { notes.Add($"'{variable.Name}' is a build secret in awid.toml, so the dashboard's plain value is not used."); continue; }
            if (tomlArgs.TryGetValue(variable.Name, out var own) && own != variable.Value) notes.Add($"'{variable.Name}' is set in awid.toml and in the dashboard: the dashboard's value is used.");
            args[variable.Name] = variable.Value ?? "";
            used.Add(variable.Name);
        }
        foreach (var (name, value) in commandLineArgs)
        {
            if (used.Remove(name)) notes.Add($"--build-arg {name} replaces the dashboard's value for this push only.");
            args[name] = value;
        }

        string? problem = null;
        foreach (var variable in dashboard.Where(v => v.Secret))
        {
            if (args.Remove(variable.Name)) notes.Add($"'{variable.Name}' is secret in the dashboard, so it is not passed as a build argument (which the image would record).");
            if (allSecrets.Contains(variable.Name) || !Mounts(dockerfile, variable.Name)) continue;
            if (string.IsNullOrEmpty(environment(variable.Name)))
                problem ??= $"The Dockerfile reads the build secret '{variable.Name}'. The dashboard has it, but a secret is never sent back, and this build runs on your machine: set it in this shell and push again. Nothing was built or sent.";
            else allSecrets.Add(variable.Name);
        }

        if (used.Count > 0) notes.Insert(0, $"Build variables from the dashboard: {string.Join(", ", used.Order(StringComparer.Ordinal))}.");
        var ownArgs = new Dictionary<string, string>(tomlArgs, StringComparer.Ordinal);
        foreach (var (name, value) in commandLineArgs) ownArgs[name] = value;
        foreach (var secret in allSecrets) ownArgs.Remove(secret);
        return new BuildInputs(args, allSecrets, ownArgs, notes, problem);
    }

    private string ReadDockerfile(AwidToml toml)
    {
        try { return File.ReadAllText(Path.Combine(Cwd, toml.Dockerfile ?? "Dockerfile")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    private static bool Mounts(string dockerfile, string secret) =>
        System.Text.RegularExpressions.Regex.IsMatch(dockerfile, $@"--mount=\S*\bid=[""']?{System.Text.RegularExpressions.Regex.Escape(secret)}(?![A-Za-z0-9_])");

    /// <summary>
    /// Sends the source of the image that was just deployed, when the owner asked for it (<c>--save-source</c>, <c>save_source = true</c>) or did before. The deployment is done by now:
    /// whatever goes wrong here is a warning.
    /// </summary>
    private async Task SaveSourceAsync(CommandLine command, AwidToml toml, string deploymentId, string imageRef, BuildInputs inputs, bool savedBefore, CancellationToken ct)
    {
        if (!savedBefore && !toml.SaveSource && !command.Has("save-source")) return;

        string? archive = null;
        try
        {
            var files = Init.DockerIgnore.Load(Cwd, toml.Dockerfile ?? "Dockerfile").SecretFilesInContext(Cwd);
            if (files.Count > 0)
            {
                error.WriteLine($"The source was not saved: it would contain files that look like credentials ({string.Join(", ", files.Take(5))}). Add them to .dockerignore and push again.");
                return;
            }

            output.WriteLine("Saving the source, so that a change of a build variable in the dashboard can build the image...");
            (archive, var problem) = await new SourceSnapshot(_docker, Cwd, temporaryRoot).CreateAsync(toml.Dockerfile, imageRef, inputs.OwnArgs, inputs.Secrets, ct);
            if (archive is null) { error.WriteLine($"Warning: the source was not saved. {problem} Your deployment is not affected."); return; }

            var size = new FileInfo(archive).Length;
            if (size > SourceSnapshot.MaxBytes)
            {
                error.WriteLine($"Warning: the source was not saved: it is {size / 1024 / 1024} MB and the limit is {SourceSnapshot.MaxBytes / 1024 / 1024} MB. Leave out what the build does not need with .dockerignore. Your deployment is not affected.");
                return;
            }

            if (BuildClient(command, TimeSpan.FromMinutes(10)) is not { } client) return;
            await client.SaveSourceAsync(deploymentId, archive, ct);
            output.WriteLine("Source saved (encrypted). Remove it at any time in the dashboard, under Build variables.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { error.WriteLine("Cancelled. The source was not saved; your deployment is not affected."); }
        catch (Exception ex) when (ex is DeployException or HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"Warning: the source was not saved ({ex.Message}). Your deployment is not affected.");
        }
        finally
        {
            if (archive is not null) try { File.Delete(archive); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
