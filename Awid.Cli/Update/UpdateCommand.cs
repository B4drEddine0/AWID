namespace Awid.Cli.Update;

/// <summary>
/// <c>awid update</c>: install the newest stable release; <c>--check</c>: only say whether one is available; <c>--version &lt;v&gt;</c>: install that release (also an older one).
/// Works without an AWID account and without the Deploy API: it only reads the public release source.
/// </summary>
public sealed class UpdateCommand(TextWriter output, TextWriter error, HttpClient http, Uri releasesBase, string currentVersion, Installation installation, UpdatePlatform? platform, string? platformProblem,
    Func<string, CancellationToken, Task<string?>>? reportedVersion = null)
{
    public const string Usage = """
        Usage:
          awid update                     Install the newest stable release of the AWID CLI
          awid update --check             Only say whether a newer release is available (installs nothing)
          awid update --version <version> Install that release (for example 0.2.0), also an older one
        Releases come from https://awid.dev/releases and are verified (SHA-256) before anything is replaced.
        The previous version is kept next to the executable as awid.old (awid.exe.old on Windows).
        """;

    /// <summary>The command for this process: the official release source, this machine's build, the way this CLI was installed.</summary>
    public static UpdateCommand ForThisProcess(TextWriter output, TextWriter error, string currentVersion)
    {
        var (platform, problem) = UpdatePlatform.Detect();
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"awid-cli/{currentVersion}");
        return new UpdateCommand(output, error, http, Updater.OfficialReleases, currentVersion, Installation.Current(platform?.ExecutableName ?? (OperatingSystem.IsWindows() ? "awid.exe" : "awid")), platform, problem);
    }

    public async Task<int> RunAsync(CommandLine command, CancellationToken ct)
    {
        if (command.Has("help")) { output.WriteLine(Usage); return ExitCodes.Success; }
        if (!command.TryGetUnknown(out var unknown, "check", "version", "help")) return Fail($"Unknown option '--{unknown}'.", ExitCodes.Usage);
        if (command.Positionals.Count > 0) return Fail($"Unexpected argument '{command.Positionals[0]}'.", ExitCodes.Usage);
        var check = command.Has("check");

        ReleaseVersion? requested = null;
        if (command.Has("version"))
        {
            if (check) return Fail("--check and --version cannot be used together.", ExitCodes.Usage);
            var text = command.Get("version");
            if (string.IsNullOrWhiteSpace(text) || !ReleaseVersion.TryParse(text, out requested))
                return Fail($"Invalid version '{text}'. Use a form such as 0.2.0.", ExitCodes.Usage);
        }

        if (platform is null) return Fail(platformProblem ?? "There is no AWID build for this machine.", ExitCodes.Error);
        if (platform.Note is not null) output.WriteLine(platform.Note);

        ReleaseVersion.TryParse(currentVersion, out var current);
        output.WriteLine($"Installed: awid {currentVersion} ({installation.Description}).");

        // Nothing is written anywhere unless the CLI can replace itself; checking is always possible.
        if (!check && !installation.CanSelfUpdate) return Fail($"This CLI cannot update itself. {installation.HowToUpdate}", ExitCodes.Error);

        var updater = new Updater(http, releasesBase, platform, output, reportedVersion);
        ReleaseCandidate release;
        try
        {
            output.WriteLine(requested is null ? "Checking for the latest release..." : $"Looking up release {requested}...");
            release = await updater.FindAsync(requested, ct);
        }
        catch (UpdateException ex) { return Fail(ex.Message, ExitCodes.Error); }

        var comparison = current is null ? 1 : release.Version.CompareTo(current);
        if (check)
        {
            output.WriteLine($"Latest:    awid {release.Version}.");
            if (comparison > 0)
            {
                output.WriteLine($"An update is available: {currentVersion} -> {release.Version}. Run 'awid update' to install it.");
                if (!installation.CanSelfUpdate) output.WriteLine(installation.HowToUpdate);
            }
            else output.WriteLine(comparison == 0 ? "You have the latest version." : "You have a newer version than the latest release.");
            return ExitCodes.Success;
        }

        if (comparison == 0) { output.WriteLine($"awid {release.Version} is already installed. Nothing to do."); return ExitCodes.Success; }
        if (comparison < 0 && requested is null) { output.WriteLine($"The installed version ({currentVersion}) is newer than the latest release ({release.Version}). Nothing to do."); return ExitCodes.Success; }
        output.WriteLine(comparison > 0 ? $"Updating awid {currentVersion} -> {release.Version}." : $"Installing the older release {release.Version} (asked for with --version).");

        var executable = ResolveExecutable(installation.ExecutablePath!);
        var work = Path.Combine(Path.GetTempPath(), "awid-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            Updater.EnsureWritable(executable);
            using var folderLock = Updater.LockFolder(executable);
            Directory.CreateDirectory(work);
            var archive = await updater.DownloadAndVerifyAsync(release, work, ct);

            var unpacked = Directory.CreateDirectory(Path.Combine(work, "unpacked")).FullName;
            var staged = updater.Extract(archive, unpacked);
            // Run only now that it is verified, and only to read its version.
            var stagedVersion = await updater.VersionOfAsync(staged, ct);
            if (stagedVersion != release.Version.Text)
                return Fail($"The downloaded executable reports {(stagedVersion ?? "no version")}, not {release.Version}. Nothing was installed.", ExitCodes.Error);

            output.WriteLine($"Replacing {executable}...");
            await updater.ReplaceAsync(executable, staged, release.Version.Text, ct);
        }
        catch (UpdateException ex)
        {
            return Fail(ex.Message, ExitCodes.Error);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine("Interrupted. Nothing was installed; the CLI is unchanged.");
            return ExitCodes.Error;
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        output.WriteLine($"awid {release.Version} is installed at {executable}.");
        output.WriteLine($"The previous version ({currentVersion}) is kept as {Updater.BackupPath(executable)}; it is replaced by the next update.");
        return ExitCodes.Success;
    }

    /// <summary>The file to replace: the executable itself, also when it was started through a symbolic link (the link stays as it is).</summary>
    private static string ResolveExecutable(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(path);
        }
        catch (IOException) { return Path.GetFullPath(path); }
    }

    private int Fail(string message, int code)
    {
        error.WriteLine($"Error: {message}");
        if (code == ExitCodes.Usage) error.WriteLine("Run 'awid update --help' for usage.");
        return code;
    }
}
