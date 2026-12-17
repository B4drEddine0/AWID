using System.Text.RegularExpressions;
using Awid.Cli.Deploy.Env;
using Awid.Cli.Deploy.Init;

namespace Awid.Cli.Deploy;

/// <summary>
/// <c>awid deploy env list | set | remove</c>: the runtime environment variables of a deployment. Values never travel on the command line: a value is typed at a hidden prompt, read from
/// standard input, taken from the CLI's own environment (<c>--from-env</c>) or read from a file (<c>--from-file</c>). A value on the command line is accepted only for a variable that is
/// PLAIN, because the shell history and the process list keep it. A secret's value is never shown by anything, here or in the dashboard. A change is ONE update on the platform: one restart, health-checked, rolled back when
/// the new version does not become healthy.
/// </summary>
public sealed partial class DeployCommand
{
    private const string EnvUsage = """
        Usage:
          awid deploy env list   [<id>]                      Show the variables (secret values are never shown)
          awid deploy env set    [<id>] NAME [NAME ...]      Set variables; each value is asked for at a hidden prompt
                                 [--stdin]                   read the value of ONE variable from standard input
                                 [--from-env]                take each value from this shell's environment variable of the same name
                                 [--from-file <path>]        set every variable of a .env-style file
                                 [--secret | --plain]        mark the variables secret (hidden) or plain (shown); without either, a name that
                                                             looks like a credential, and any name AWID is unsure about, is secret
                                 NAME=VALUE                  only for a PLAIN variable (a value here stays in your shell history)
          awid deploy env remove [<id>] NAME [NAME ...]      Remove variables
        Without <id>, the deployment named in awid.toml in the current folder is used.
        Saving applies the change at once: the deployment restarts ONCE (a brief interruption), the new version must pass its
        health check within 45 seconds or the previous version and variables are restored. Add --yes to skip the question.
        """;

    private static readonly Regex DeploymentIdText = new(@"^[0-9a-f]{32}\z", RegexOptions.Compiled);
    private static readonly Regex VariableName = new(@"^[A-Za-z_][A-Za-z0-9_]{0,254}\z", RegexOptions.Compiled);

    private async Task<int> EnvAsync(CommandLine command, CancellationToken ct)
    {
        var action = command.Positionals.FirstOrDefault();
        if (action is not ("list" or "set" or "remove")) return UsageWith(EnvUsage);
        var rest = new CommandLine(command.Positionals.Skip(1).ToList(), command.Options);

        foreach (var option in command.Options.Keys)
        {
            var allowed = action switch
            {
                "list" => new[] { "gateway", "token", "help" },
                "set" => new[] { "gateway", "token", "help", "stdin", "from-env", "from-file", "secret", "plain", "yes" },
                _ => new[] { "gateway", "token", "help", "yes" },
            };
            if (!allowed.Contains(option)) return UsageWith($"Unknown option '--{option}' for 'awid deploy env {action}'.\n{EnvUsage}");
        }

        return action switch
        {
            "list" => await EnvListAsync(rest, ct),
            "set" => await EnvSetAsync(rest, ct),
            _ => await EnvRemoveAsync(rest, ct),
        };
    }

    private int UsageWith(string text)
    {
        error.WriteLine(text);
        return ExitCodes.Usage;
    }

    // ---- which deployment ------------------------------------------------------------------------------------------------------------------------

    /// <summary>The deployment (id, name) the command is about: a leading 32-character id, else the one named in awid.toml. Null after saying why.</summary>
    private async Task<(string Id, string Name)?> ResolveEnvTargetAsync(DeployApiClient client, List<string> positionals, CancellationToken ct)
    {
        if (positionals.Count > 0 && DeploymentIdText.IsMatch(positionals[0]))
        {
            var id = positionals[0];
            positionals.RemoveAt(0);
            var found = await client.GetAsync(id, ct);
            if (found is null)
            {
                error.WriteLine($"No deployment '{id}' among yours. Run 'awid deploy list' to see them.");
                return null;
            }
            return (found.DeploymentId, found.Name);
        }

        string name;
        try
        {
            var toml = AwidToml.TryLoad(Cwd);
            if (toml is null || string.IsNullOrEmpty(toml.Name))
            {
                error.WriteLine("Give the deployment id, or run this in a folder with an awid.toml that has a 'name'.");
                return null;
            }
            name = toml.Name;
        }
        catch (FormatException ex)
        {
            error.WriteLine($"Error reading awid.toml: {ex.Message}");
            return null;
        }

        var (single, all) = DeployApiClient.FindByName(await client.ListAsync(ct), name);
        if (all.Count == 0)
        {
            error.WriteLine($"No deployment named '{name}' (the name in awid.toml). Run 'awid deploy push' to create it, or 'awid deploy list' to see yours.");
            return null;
        }
        if (single is null) { ReportAmbiguous(name, all); return null; }
        return (single.DeploymentId, single.Name);
    }

    // ---- list ------------------------------------------------------------------------------------------------------------------------------------

    private async Task<int> EnvListAsync(CommandLine command, CancellationToken ct)
    {
        var client = BuildClient(command);
        if (client is null) return ExitCodes.Error;
        try
        {
            var positionals = command.Positionals.ToList();
            if (await ResolveEnvTargetAsync(client, positionals, ct) is not { } target) return ExitCodes.Error;
            if (positionals.Count > 0) return UsageWith($"Unexpected argument '{positionals[0]}'.\n{EnvUsage}");

            var environment = await client.GetEnvironmentAsync(target.Id, ct);
            if (environment is null) return NoEnvironmentApi();

            var variables = environment.Variables.OrderBy(v => v.Name, StringComparer.Ordinal).ToList();
            output.WriteLine($"Environment of '{target.Name}' ({variables.Count} of at most {(environment.Max > 0 ? environment.Max : 128)} variables). Secret values are never shown.");
            if (variables.Count == 0)
            {
                output.WriteLine("  (none) Set one with: awid deploy env set NAME");
                return ExitCodes.Success;
            }

            var width = Math.Max(4, variables.Max(v => v.Name.Length));
            output.WriteLine($"  {"NAME".PadRight(width)}  KIND    VALUE");
            foreach (var v in variables)
                output.WriteLine($"  {v.Name.PadRight(width)}  {(v.Secret ? "secret " : "plain  ")}  {(v.Secret ? "(hidden)" : v.Value ?? "")}");
            return ExitCodes.Success;
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    private int NoEnvironmentApi()
    {
        error.WriteLine("The platform did not return the environment of this deployment. It may be running a version without environment management; update the platform, or use 'awid.toml' [env] with 'awid deploy push'.");
        return ExitCodes.Error;
    }

    // ---- set -------------------------------------------------------------------------------------------------------------------------------------

    private async Task<int> EnvSetAsync(CommandLine command, CancellationToken ct)
    {
        if (command.Has("secret") && command.Has("plain")) return UsageWith("--secret and --plain cannot be used together.");
        var fromEnvironment = command.Has("from-env");
        var fromStdin = command.Has("stdin");
        var fromFile = command.Get("from-file");

        var positionals = command.Positionals.ToList();

        var client = BuildClient(command, _timing.UpdateRequestTimeout);
        if (client is null) return ExitCodes.Error;

        try
        {
            if (await ResolveEnvTargetAsync(client, positionals, ct) is not { } target) return ExitCodes.Error;

            // ---- what the user wants to set, and where each value comes from -----------------------------------------------------------------------------
            var wanted = new List<(string Name, string? Value, bool FromCommandLine)>();
            foreach (var arg in positionals)
            {
                var eq = arg.IndexOf('=');
                var name = eq < 0 ? arg : arg[..eq];
                // Never echo the argument: it may contain the value.
                if (!VariableName.IsMatch(name)) return UsageWith("A variable name is not valid (letters, digits and '_', not starting with a digit, at most 255 characters).");
                wanted.Add((name, eq < 0 ? null : arg[(eq + 1)..], eq >= 0));
            }

            if (fromFile is not null)
            {
                var (values, problem) = ReadEnvFile(fromFile);
                if (problem is not null) { error.WriteLine(problem); return ExitCodes.Error; }
                foreach (var kv in values!) wanted.Add((kv.Key, kv.Value, false));
            }

            if (wanted.Count == 0) return UsageWith("Give at least one variable name.\n" + EnvUsage);
            var duplicate = wanted.GroupBy(w => w.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
            if (duplicate is not null) return UsageWith($"'{duplicate.Key}' is given more than once.");
            if (fromStdin && (wanted.Count(w => w.Value is null) != 1 || wanted.Any(w => w.Value is not null && fromFile is null))) return UsageWith("--stdin reads the value of exactly ONE variable: give just its name.");

            var environment = await client.GetEnvironmentAsync(target.Id, ct);
            if (environment is null) return NoEnvironmentApi();
            var existing = environment.Variables.ToDictionary(v => v.Name, StringComparer.Ordinal);

            // ---- values, flags, and what must not be on a command line --------------------------------------------------------------------------------------
            bool? explicitSecret = command.Has("secret") ? true : command.Has("plain") ? false : null;
            var set = new List<EnvironmentSetDto>();
            var lines = new List<string>();
            foreach (var (name, supplied, fromCommandLine) in wanted)
            {
                var isNew = !existing.ContainsKey(name);
                var classification = SecretNames.Classify(name);
                bool? secret = explicitSecret ?? (isNew ? classification.Secret : null);
                var willBeSecret = secret ?? existing[name].Secret;

                if (fromCommandLine && willBeSecret)
                {
                    error.WriteLine($"'{name}' would be a secret, so its value must not be on the command line (your shell history and the process list keep it).");
                    error.WriteLine("  Give the value another way:  awid deploy env set " + name + "            (hidden prompt)");
                    error.WriteLine("                               awid deploy env set " + name + " --stdin    (from standard input)");
                    error.WriteLine("                               awid deploy env set " + name + " --from-env (from this shell's variable of that name)");
                    if (explicitSecret is null && isNew && classification.Secret) error.WriteLine($"  If it is NOT secret, say so with --plain ({classification.Reason}).");
                    return ExitCodes.Usage;
                }

                var value = supplied;
                if (value is null)
                {
                    if (fromEnvironment)
                    {
                        value = _environment(name);
                        if (value is null) { error.WriteLine($"--from-env: this shell has no variable named '{name}'."); return ExitCodes.Error; }
                    }
                    else if (fromStdin)
                    {
                        value = _input.ReadToEnd();
                        if (value.EndsWith("\r\n", StringComparison.Ordinal)) value = value[..^2];
                        else if (value.EndsWith('\n')) value = value[..^1];
                    }
                    else if (_interactive)
                    {
                        value = ReadHidden($"Value for {name} (input is hidden): ");
                        if (value is null) { error.WriteLine("No value was entered; nothing was changed."); return ExitCodes.Error; }
                    }
                    else
                    {
                        error.WriteLine($"No value for '{name}': there is no terminal to ask on. Use --stdin, --from-env or --from-file.");
                        return ExitCodes.Usage;
                    }
                }

                if (value.Contains('\0')) { error.WriteLine($"The value of '{name}' contains a NUL character, which an environment variable cannot hold."); return ExitCodes.Error; }

                // Changing only the flag of an existing variable is a separate thing from changing its value: a value that is exactly what is stored cannot be known here, so a value is always sent.
                set.Add(new EnvironmentSetDto { Name = name, Value = value, Secret = secret });
                var kind = willBeSecret ? "secret" : "plain";
                var why = explicitSecret is not null ? $"{kind}: you said --{(explicitSecret == true ? "secret" : "plain")}" : isNew ? $"{kind}: {classification.Reason}" : $"{kind}: unchanged";
                lines.Add($"  {(isNew ? "add   " : "update")}  {name}   ({why})");
            }

            return await ApplyEnvironmentAsync(command, client, target, new EnvironmentChangeDto { Set = set }, lines, ct);
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    private (Dictionary<string, string>? Values, string? Problem) ReadEnvFile(string path)
    {
        string text;
        try
        {
            var full = Path.GetFullPath(path, Cwd);
            var info = new FileInfo(full);
            if (!info.Exists) return (null, $"--from-file: '{path}' does not exist.");
            if (info.Length > 1024 * 1024) return (null, $"--from-file: '{path}' is larger than 1 MB.");
            text = File.ReadAllText(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, $"--from-file: '{path}' could not be read.");
        }

        var parsed = DotEnvFile.Parse(text);
        if (parsed.Problems.Count > 0) return (null, $"--from-file: '{path}' has problems (no values are shown):\n  " + string.Join("\n  ", parsed.Problems));
        if (parsed.Values.Count == 0) return (null, $"--from-file: '{path}' has no variables.");
        if (parsed.References.Count > 0)
            error.WriteLine($"Note: the value of {string.Join(", ", parsed.References)} refers to another variable ($NAME). It is sent as it is written: write the full value if your app does not expand it.");
        return (parsed.Values.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal), null);
    }

    /// <summary>Reads a line without echoing it when there is a terminal; reads a line from the (redirected or supplied) input otherwise. The prompt goes to standard error, so that it does not end up in captured output.</summary>
    private string? ReadHidden(string prompt)
    {
        error.Write(prompt);
        error.Flush();
        if (_customInput || Console.IsInputRedirected) return _input.ReadLine();

        var buffer = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { error.WriteLine(); return buffer.ToString(); }
            if (key.Key == ConsoleKey.Backspace) { if (buffer.Length > 0) buffer.Length--; }
            else if (!char.IsControl(key.KeyChar)) buffer.Append(key.KeyChar);
        }
    }

    // ---- remove ----------------------------------------------------------------------------------------------------------------------------------

    private async Task<int> EnvRemoveAsync(CommandLine command, CancellationToken ct)
    {
        var positionals = command.Positionals.ToList();
        var client = BuildClient(command, _timing.UpdateRequestTimeout);
        if (client is null) return ExitCodes.Error;

        try
        {
            if (await ResolveEnvTargetAsync(client, positionals, ct) is not { } target) return ExitCodes.Error;
            if (positionals.Count == 0) return UsageWith("Give at least one variable name to remove.\n" + EnvUsage);
            foreach (var name in positionals)
                if (!VariableName.IsMatch(name) ) return UsageWith("A variable name is not valid.");
            var duplicate = positionals.GroupBy(n => n, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
            if (duplicate is not null) return UsageWith($"'{duplicate.Key}' is given more than once.");

            var environment = await client.GetEnvironmentAsync(target.Id, ct);
            if (environment is null) return NoEnvironmentApi();
            var existing = environment.Variables.Select(v => v.Name).ToHashSet(StringComparer.Ordinal);

            var missing = positionals.Where(n => !existing.Contains(n)).ToList();
            var removing = positionals.Where(existing.Contains).ToList();
            foreach (var name in missing) error.WriteLine($"'{name}' is not set on '{target.Name}'.");
            if (removing.Count == 0)
            {
                output.WriteLine("Nothing to remove; the deployment was not restarted.");
                return missing.Count > 0 ? ExitCodes.Error : ExitCodes.Success;
            }

            var lines = removing.Select(n => $"  remove  {n}").ToList();
            return await ApplyEnvironmentAsync(command, client, target, new EnvironmentChangeDto { Remove = removing }, lines, ct);
        }
        catch (DeployException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    // ---- apply -----------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Shows the change and its consequence, asks once (unless --yes), and sends it as ONE update.</summary>
    private async Task<int> ApplyEnvironmentAsync(CommandLine command, DeployApiClient client, (string Id, string Name) target, EnvironmentChangeDto change, IReadOnlyList<string> lines, CancellationToken ct)
    {
        output.WriteLine($"Changes to '{target.Name}':");
        foreach (var line in lines) output.WriteLine(line);
        output.WriteLine();
        output.WriteLine($"Saving applies this now and restarts '{target.Name}' ONCE, however many variables change. There is a brief interruption while the new container starts.");
        output.WriteLine("The new version has 45 seconds to pass its health check; if it does not, the previous version and its previous variables are restored automatically.");

        if (!command.Has("yes"))
        {
            if (!_interactive)
            {
                error.WriteLine("Not applied: there is no terminal to ask on. Add --yes to apply the change and restart without a question.");
                return ExitCodes.Usage;
            }

            output.Write("Apply and restart now? [y/N] ");
            output.Flush();
            var answer = _input.ReadLine()?.Trim();
            if (!(string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase)))
            {
                output.WriteLine("Nothing was changed.");
                return ExitCodes.Error;
            }
        }

        try
        {
            output.WriteLine("Applying...");
            var result = await client.ChangeEnvironmentAsync(target.Id, change, ct);

            if (!result.Changed)
            {
                output.WriteLine(result.Message ?? "Nothing changed; the deployment was not restarted.");
                return ExitCodes.Success;
            }

            output.WriteLine();
            output.WriteLine("Environment saved. The deployment was restarted once with the new variables.");
            Summarise("added", result.Added); Summarise("updated", result.Updated); Summarise("removed", result.Removed);
            Summarise("now plain", result.NowPlain); Summarise("now secret", result.NowSecret);
            foreach (var name in result.NotFound) output.WriteLine($"  not set (ignored): {name}");
            output.WriteLine($"Run 'awid deploy status' to see it start, or 'awid deploy logs {target.Id}' for its output.");
            return ExitCodes.Success;
        }
        catch (UpdateOutcomeUnknownException ex)
        {
            error.WriteLine($"No confirmation from the platform: {ex.Message}");
            error.WriteLine("The change was sent and may still be applying. It will NOT be sent again. Check 'awid deploy status' until it no longer shows 'updating', then 'awid deploy env list'.");
            return ExitCodes.Error;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine("Interrupted. The change was already sent and may still be applying; it was not stopped and it will not be sent again.");
            error.WriteLine("Check 'awid deploy status' before you change the environment again.");
            return ExitCodes.Error;
        }

        void Summarise(string what, List<string> names)
        {
            if (names.Count > 0) output.WriteLine($"  {what}: {string.Join(", ", names)}");
        }
    }

    // ---- 'awid deploy push' with an [env] section ----------------------------------------------------------------------------------------------

    /// <summary>
    /// A push whose <c>awid.toml</c> has an <c>[env]</c> section (or <c>--env</c>) states the COMPLETE set and would REMOVE the variables that are not listed. Those are named here, exactly, and the push
    /// goes on only with explicit consent: a typed yes at a terminal, or <c>--allow-env-removal</c> where there is none (CI). Nothing is removed silently. False: the push must stop (already explained).
    /// </summary>
    private bool EnvironmentRemovalAllowed(CommandLine command, DeploymentDto? existing, IReadOnlyCollection<string> listed, bool sendEnvironment, HashSet<string> approved)
    {
        if (!sendEnvironment || existing is null) return true;

        var removed = existing.EnvVarNames?.Where(n => !listed.Contains(n, StringComparer.Ordinal) && !approved.Contains(n)).Order(StringComparer.Ordinal).ToList();
        if (existing.EnvVarNames is not null && removed!.Count == 0) return true;

        if (existing.EnvVarNames is null)
        {
            error.WriteLine($"The platform could not tell which variables '{existing.Name}' has now. An [env] section replaces ALL of them, so some might be removed.");
        }
        else
        {
            error.WriteLine($"This push would REMOVE {removed!.Count} environment variable(s) of '{existing.Name}': awid.toml's [env] (or --env) does not list them.");
            foreach (var name in removed) error.WriteLine($"    {name}");
            error.WriteLine("  (Their values cannot be read back. To keep them, add them to [env], or remove the [env] section and manage variables with 'awid deploy env'.)");
        }

        if (command.Has("allow-env-removal"))
        {
            output.WriteLine("--allow-env-removal given: continuing.");
            foreach (var name in removed ?? []) approved.Add(name);
            return true;
        }

        if (!_interactive)
        {
            error.WriteLine("Nothing was built or pushed. There is no terminal to ask on: add --allow-env-removal to remove them, or fix awid.toml.");
            return false;
        }

        error.Write("Type 'yes' to remove them and continue: ");
        error.Flush();
        if (string.Equals(_input.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var name in removed ?? []) approved.Add(name);
            return true;
        }
        error.WriteLine("Nothing was built or pushed.");
        return false;
    }
}
