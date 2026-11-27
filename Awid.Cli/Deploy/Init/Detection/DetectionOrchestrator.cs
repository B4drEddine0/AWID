namespace Awid.Cli.Deploy.Init.Detection;

/// <summary>
/// Finds out what a project is. It reads the folder's manifests (never its directory name alone), lets every detector report what it recognises, then decides, and where the
/// evidence does not decide it says so instead of guessing:
/// <list type="bullet">
///   <item>Technologies that contain one another are merged (a Next.js app is not also "a Node server"; a hosted Blazor client is part of its server).</item>
///   <item>Several technologies of similar strength are an <see cref="DetectionStatus.Ambiguous"/> outcome: the developer chooses with <c>--tech</c>.</item>
///   <item>Projects only in sub-folders and workspace roots are reported with the folders found, never silently picked.</item>
///   <item>A Dockerfile the developer already has is reported; whoever uses the outcome must keep it.</item>
/// </list>
/// </summary>
public static class DetectionOrchestrator
{
    /// <summary>How far ahead the best candidate must be to be chosen without asking.</summary>
    public const int ClearMargin = 20;

    public static IReadOnlyList<IProjectDetector> DefaultDetectors { get; } =
        [new NodeDetector(), new DotNetDetector(), new PythonDetector(), new GoDetector(), new JavaDetector(), new PhpDetector(), new RailsDetector(), new StaticSiteDetector(), new RecognizedOnlyDetector()];

    private static readonly string[] WorkspaceMarkers = ["pnpm-workspace.yaml", "turbo.json", "nx.json", "lerna.json", "rush.json"];

    private static readonly string[] ProjectMarkers =
        ["package.json", "pom.xml", "build.gradle", "build.gradle.kts", "composer.json", "requirements.txt", "pyproject.toml", "Pipfile", "go.mod", "Gemfile", "index.html", "manage.py"];

    public static DetectionOutcome Detect(string directory, IEnumerable<IProjectDetector>? detectors = null, string? forceTech = null)
    {
        var all = (detectors ?? DefaultDetectors).ToList();
        var facts = DirectoryFacts.Load(directory);
        var notes = new List<string>(facts.Notes);
        if (facts.PackageError is not null) notes.Add(facts.PackageError);

        var candidates = Merge(all.SelectMany(d => d.Detect(facts)).ToList());
        var filesFound = facts.Files.Where(f => ProjectMarkers.Contains(f, StringComparer.OrdinalIgnoreCase) || f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                                                f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)).Order().ToList();
        var nested = FindNested(directory, all);
        var dockerfile = facts.ExistingDockerfile;
        var workspaceRoot = facts.Package?.HasWorkspaces == true || WorkspaceMarkers.Any(facts.Has);

        // An explicit choice (--tech) wins when it names one of the candidates; an unknown name is reported, never ignored.
        if (forceTech is not null)
        {
            var forced = candidates.Concat(nested).Where(c => c.Tech.Equals(forceTech, StringComparison.OrdinalIgnoreCase)).OrderByDescending(c => c.Score).FirstOrDefault();
            if (forced is null)
            {
                notes.Add($"--tech {forceTech}: nothing in this folder was recognised as '{forceTech}'.");
                return new DetectionOutcome(DetectionStatus.NotFound, null, candidates, nested, dockerfile, notes, filesFound);
            }
            return Decide(forced, candidates, nested, dockerfile, notes, filesFound);
        }

        // A workspace root: its apps need a build from the workspace, which a one-folder Dockerfile cannot do.
        if (workspaceRoot && nested.Any(c => c.Supported))
        {
            notes.Add("This folder is a workspace root (it lists workspaces or has Turborepo/Nx/pnpm workspace files). Its apps import their sibling packages, so building one needs the whole workspace.");
            return new DetectionOutcome(DetectionStatus.Monorepo, null, candidates, nested, dockerfile, notes, filesFound);
        }

        if (candidates.Count == 0)
        {
            return nested.Count > 0
                ? new DetectionOutcome(DetectionStatus.NestedProjects, null, candidates, nested, dockerfile, notes, filesFound)
                : new DetectionOutcome(DetectionStatus.NotFound, null, candidates, nested, dockerfile, notes, filesFound);
        }

        var ranked = candidates.OrderByDescending(c => c.Score).ThenBy(c => c.Tech, StringComparer.Ordinal).ToList();
        var top = ranked[0];
        var second = ranked.Count > 1 ? ranked[1] : null;

        if (second is not null && top.Score - second.Score < ClearMargin)
        {
            // Two close candidates, in different projects or technologies: never pick one silently.
            notes.Add($"{top.Label} and {second.Label} fit about equally well.");
            return new DetectionOutcome(DetectionStatus.Ambiguous, null, ranked, nested, dockerfile, notes, filesFound);
        }

        return Decide(top, ranked, nested, dockerfile, notes, filesFound);
    }

    private static DetectionOutcome Decide(DetectionCandidate chosen, IReadOnlyList<DetectionCandidate> candidates, IReadOnlyList<DetectionCandidate> nested,
        string? dockerfile, List<string> notes, IReadOnlyList<string> filesFound)
    {
        foreach (var other in candidates.Where(c => c != chosen))
            notes.Add($"Also found: {other.Label}.");
        var status = chosen.Supported ? DetectionStatus.Detected : DetectionStatus.RecognizedUnsupported;
        return new DetectionOutcome(status, chosen, candidates, nested, dockerfile, notes, filesFound);
    }

    // ---- merging technologies that contain one another ----------------------------------------------------------------------------------------

    /// <summary>For each technology, the technologies it already includes (so that a project is not reported as both).</summary>
    private static readonly Dictionary<string, string[]> Includes = new()
    {
        [Tech.NextJs] = [Tech.NodeServer, Tech.NodeApp, Tech.Vite],
        [Tech.NestJs] = [Tech.NodeServer, Tech.NodeApp],
        [Tech.Angular] = [Tech.NodeApp],
        [Tech.AngularSsr] = [Tech.NodeServer, Tech.NodeApp],
        [Tech.Nuxt] = [Tech.NodeServer, Tech.NodeApp, Tech.Vite],
        [Tech.SvelteKit] = [Tech.NodeServer, Tech.NodeApp, Tech.Vite],
        [Tech.Astro] = [Tech.NodeServer, Tech.NodeApp, Tech.Vite],
        [Tech.Remix] = [Tech.NodeServer, Tech.NodeApp, Tech.Vite],
        [Tech.Vite] = [Tech.NodeApp],
        [Tech.CreateReactApp] = [Tech.NodeApp],
        [Tech.VueCli] = [Tech.NodeApp],
        [Tech.NodeServer] = [Tech.NodeApp],
        [Tech.SpringBoot] = [Tech.Java],
        [Tech.Quarkus] = [Tech.Java],
        // A PHP or Rails app with a package.json beside it uses Node for its frontend assets: that is part of the app, not a second thing to deploy (the template warns the build does not run it).
        [Tech.Laravel] = [Tech.Php, Tech.NodeApp, Tech.NodeServer, Tech.Vite, Tech.CreateReactApp, Tech.VueCli],
        [Tech.Symfony] = [Tech.Php, Tech.NodeApp, Tech.NodeServer, Tech.Vite, Tech.CreateReactApp, Tech.VueCli],
        [Tech.Django] = [Tech.Python],
        [Tech.FastApi] = [Tech.Python],
        [Tech.Flask] = [Tech.Python],
        [Tech.Rails] = ["ruby", Tech.NodeApp, Tech.NodeServer, Tech.Vite, Tech.CreateReactApp, Tech.VueCli],
    };

    private static List<DetectionCandidate> Merge(List<DetectionCandidate> found)
    {
        var kept = new List<DetectionCandidate>();
        foreach (var candidate in found)
        {
            var includedBy = found.Any(other => other != candidate && other.ProjectDir == candidate.ProjectDir &&
                                                Includes.TryGetValue(other.Tech, out var included) && included.Contains(candidate.Tech));
            if (includedBy) continue;

            // A static site next to any real project is that project's own index.html or output, not a site of its own.
            if (candidate.Tech == Tech.Static && found.Any(other => other.Tech != Tech.Static && other.ProjectDir == "")) continue;
            kept.Add(candidate);
        }
        return kept;
    }

    // ---- projects in sub-folders -------------------------------------------------------------------------------------------------------------

    private static List<DetectionCandidate> FindNested(string root, IEnumerable<IProjectDetector> detectors)
    {
        var result = new List<DetectionCandidate>();
        var all = detectors.ToList();
        var visited = 0;

        void Walk(string directory, int depth)
        {
            if (depth > 2 || visited > 60) return;
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(directory).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

            foreach (var child in children)
            {
                var name = Path.GetFileName(child);
                if (DirectoryFacts.IgnoredDirectories.Contains(name) || name.StartsWith('.')) continue;
                visited++;

                var facts = DirectoryFacts.Load(child, root);
                var relative = Path.GetRelativePath(root, child).Replace('\\', '/');
                var found = Merge(all.SelectMany(d => d.Detect(facts)).ToList());
                if (found.Count > 0) result.AddRange(found.Select(c => c with { ProjectDir = relative }));
                else Walk(child, depth + 1);
            }
        }

        Walk(Path.GetFullPath(root), 1);
        return result;
    }

    // ---- what the developer is told -------------------------------------------------------------------------------------------------------------

    /// <summary>The explanation of an outcome, in the words init prints. Always says what AWID found, never only what it decided.</summary>
    public static IReadOnlyList<string> Describe(DetectionOutcome outcome)
    {
        var lines = new List<string>();
        switch (outcome.Status)
        {
            case DetectionStatus.Detected:
                lines.Add($"Detected: {outcome.Chosen!.Label}");
                foreach (var e in outcome.Chosen.Evidence) lines.Add($"  - {e}");
                break;
            case DetectionStatus.RecognizedUnsupported:
                lines.Add($"Recognised: {outcome.Chosen!.Label}");
                foreach (var e in outcome.Chosen.Evidence) lines.Add($"  - {e}");
                lines.Add(outcome.Chosen.UnsupportedReason ?? "AWID has no generator for it yet.");
                break;
            case DetectionStatus.Ambiguous:
                lines.Add("AWID found more than one technology and will not guess which one you want to deploy:");
                foreach (var c in outcome.Candidates) lines.Add($"  - {c.Label}   (--tech {c.Tech}){(c.Supported ? "" : "   [no generator yet]")}");
                lines.Add("Run again with --tech <name>, or provide your own Dockerfile.");
                break;
            case DetectionStatus.NestedProjects:
                lines.Add("This folder has no project of its own, but its sub-folders do:");
                foreach (var c in outcome.Nested) lines.Add($"  - {c.ProjectDir}: {c.DisplayName}");
                lines.Add("Open one of them and run 'awid deploy init' there (AWID builds the folder you run it in).");
                break;
            case DetectionStatus.Monorepo:
                lines.Add("This folder is a workspace root. Applications found in it:");
                foreach (var c in outcome.Nested) lines.Add($"  - {c.ProjectDir}: {c.DisplayName}");
                lines.Add("An app that imports its sibling packages cannot be built from its own folder. Write a Dockerfile that builds from the workspace root and run 'awid deploy init' to use it.");
                break;
            case DetectionStatus.NotFound:
                lines.Add("AWID could not recognise this project.");
                lines.Add(outcome.FilesFound.Count > 0
                    ? $"Files found: {string.Join(", ", outcome.FilesFound)}"
                    : "No project files found (package.json, *.csproj, pom.xml, composer.json, requirements.txt, go.mod, Gemfile, index.html).");
                lines.Add("Provide your own Dockerfile and awid.toml; 'awid deploy init --name <name> --image <image>' still writes awid.toml.");
                break;
        }
        foreach (var note in outcome.Notes) lines.Add(note);
        if (outcome.ExistingDockerfile is not null) lines.Add($"A {outcome.ExistingDockerfile} already exists: AWID will use it and never overwrite it.");
        return lines;
    }
}
