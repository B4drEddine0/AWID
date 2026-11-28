using System.Text.Json;
using System.Text.RegularExpressions;

namespace Awid.Cli.Deploy.Init.Detection;

public interface IProjectDetector
{
    IEnumerable<DetectionCandidate> Detect(DirectoryFacts facts);
}

/// <summary>Shared reading of the Node ecosystem's conventions: package manager, Node version, health routes and public build-time variable names.</summary>
internal static class NodeFacts
{
    public static (string Manager, string Source, List<string> Warnings) PackageManager(DirectoryFacts facts)
    {
        var warnings = new List<string>();
        var locks = new List<string>();
        if (facts.Has("pnpm-lock.yaml")) locks.Add("pnpm");
        if (facts.Has("yarn.lock")) locks.Add("yarn");
        if (facts.HasAny("package-lock.json", "npm-shrinkwrap.json")) locks.Add("npm");
        if (facts.HasAny("bun.lockb", "bun.lock")) locks.Add("bun");

        var declared = facts.Package?.PackageManagerField is { } field && field.Contains('@') ? field[..field.IndexOf('@')] : null;
        if (declared is not null && declared is not ("npm" or "pnpm" or "yarn" or "bun")) declared = null;

        if (declared is not null)
        {
            if (locks.Count > 0 && !locks.Contains(declared))
                warnings.Add($"package.json declares {declared} (packageManager) but the lockfile is {string.Join(" and ", locks)}; using {declared}.");
            return (declared, "the packageManager field in package.json", warnings);
        }

        if (locks.Count > 1)
        {
            var chosen = locks.Contains("pnpm") ? "pnpm" : locks.Contains("yarn") ? "yarn" : locks.Contains("bun") ? "bun" : "npm";
            warnings.Add($"More than one lockfile found ({string.Join(", ", locks)}); using {chosen}. Delete the lockfiles you do not use.");
            return (chosen, "the lockfiles (several found)", warnings);
        }

        if (locks.Count == 1)
            return (locks[0], locks[0] switch { "pnpm" => "pnpm-lock.yaml", "yarn" => "yarn.lock", "bun" => "the bun lockfile", _ => "package-lock.json" }, warnings);

        warnings.Add("No lockfile found: dependencies are resolved when the image is built, so two builds can differ. Commit package-lock.json (or pnpm-lock.yaml / yarn.lock).");
        return ("npm", "no lockfile found (default)", warnings);
    }

    private static readonly Regex FirstNumber = new(@"(\d+)", RegexOptions.Compiled);

    /// <summary>The Node major version the project asks for (.nvmrc, .node-version, engines.node), or null. A range such as ">=18" yields its lower bound.</summary>
    public static int? NodeMajor(DirectoryFacts facts)
    {
        foreach (var file in new[] { ".nvmrc", ".node-version" })
            if (facts.ReadText(file, 1024) is { } text && !text.TrimStart().StartsWith("lts", StringComparison.OrdinalIgnoreCase) && FirstNumber.Match(text) is { Success: true } m &&
                int.TryParse(m.Value, out var major) && major is >= 10 and <= 40)
                return major;

        if (facts.Package?.EnginesNode is { } engines && FirstNumber.Match(engines) is { Success: true } e && int.TryParse(e.Value, out var fromEngines) && fromEngines is >= 10 and <= 40)
            return fromEngines;
        return null;
    }

    public static bool UsesTypeScript(DirectoryFacts facts) => facts.Has("tsconfig.json") || facts.Package?.Has("typescript") == true;

    private static readonly Regex HealthRoute = new(
        @"['""`](?<path>/(?:api/)?(?:health|healthz|healthcheck|health-check|_health|livez|readyz|ping))['""`/]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>A health route written in the project's own source (a bounded search of the usual server folders), or null.</summary>
    public static string? FindHealthRoute(DirectoryFacts facts, params string[] folders)
    {
        var exts = new[] { ".js", ".mjs", ".cjs", ".ts", ".mts", ".jsx", ".tsx" };
        var files = new List<string>();
        foreach (var f in new[] { "index.js", "server.js", "app.js", "main.js", "index.ts", "server.ts", "app.ts", "main.ts" })
            if (facts.Has(f)) files.Add(Path.Combine(facts.Path, f));
        files.AddRange(facts.SourceFiles(exts, 250, 5, folders.Length == 0 ? ["src", "server", "routes", "api", "app", "lib"] : folders));

        foreach (var file in files)
            if (DirectoryFacts.ReadFile(file) is { } text && HealthRoute.Match(text) is { Success: true } m)
                return m.Groups["path"].Value.ToLowerInvariant();
        return null;
    }

    private static readonly Regex EnvFileName = new(@"^\s*(?:export\s+)?(?<name>[A-Z][A-Z0-9_]*)\s*=", RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>
    /// Names (NEVER values) of the build-time public variables a project uses: the <paramref name="prefix"/>-prefixed names in its example env files, and those it reads in its code.
    /// Only names are kept; values of an .env file are never read into the result or printed.
    /// </summary>
    public static IReadOnlyList<string> PublicBuildVariables(DirectoryFacts facts, string prefix, string codePattern, params string[] folders)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in new[] { ".env.example", ".env.sample", ".env.template", ".env.production", ".env.production.local", ".env.local", ".env" })
        {
            if (facts.ReadText(file, 64 * 1024) is not { } text) continue;
            foreach (Match m in EnvFileName.Matches(text))
                if (m.Groups["name"].Value.StartsWith(prefix, StringComparison.Ordinal)) names.Add(m.Groups["name"].Value);
        }

        var code = new Regex(codePattern, RegexOptions.Compiled);
        var exts = new[] { ".js", ".mjs", ".cjs", ".jsx", ".ts", ".tsx", ".vue", ".svelte" };
        foreach (var file in facts.SourceFiles(exts, 300, 6, folders.Length == 0 ? ["src", "app", "pages", "components", "lib", "utils"] : folders))
            if (DirectoryFacts.ReadFile(file) is { } text)
                foreach (Match m in code.Matches(text)) names.Add(m.Groups["name"].Value);
        return [.. names];
    }

    public static ProjectDetails Common(DirectoryFacts facts, ProjectDetails? seed = null)
    {
        var (manager, source, warnings) = PackageManager(facts);
        var package = facts.Package;
        return (seed ?? new ProjectDetails()) with
        {
            PackageManager = manager,
            PackageManagerSource = source,
            HasLockfile = !source.StartsWith("no lockfile", StringComparison.Ordinal),
            YarnBerry = manager == "yarn" && (facts.Has(".yarnrc.yml") || (package?.PackageManagerField is { } pmf && !pmf.StartsWith("yarn@1.", StringComparison.Ordinal))),
            NodeMajor = NodeMajor(facts),
            TypeScript = UsesTypeScript(facts),
            BuildScript = package?.Script("build"),
            StartScript = package?.Script("start"),
            Warnings = [.. (seed?.Warnings ?? []), .. warnings],
        };
    }
}

/// <summary>JavaScript and TypeScript projects: Next.js, NestJS, Angular, Vite, Create React App, Vue CLI, Express-style servers, plain Node apps, and the SSR meta-frameworks AWID only recognises.</summary>
public sealed class NodeDetector : IProjectDetector
{
    private static readonly string[] ServerFrameworks = ["express", "fastify", "koa", "@hapi/hapi", "restify", "hono", "@koa/router", "polka", "micro"];

    public IEnumerable<DetectionCandidate> Detect(DirectoryFacts facts)
    {
        var p = facts.Package;
        if (p is null) yield break;

        // ---- meta-frameworks that need their own server runtime: recognised, not generated (yet) -----------------------------------------------
        foreach (var (dependency, tech, name) in new[]
                 {
                     ("nuxt", Tech.Nuxt, "Nuxt"), ("@sveltejs/kit", Tech.SvelteKit, "SvelteKit"), ("astro", Tech.Astro, "Astro"),
                     ("@remix-run/node", Tech.Remix, "Remix"), ("@remix-run/serve", Tech.Remix, "Remix"), ("@react-router/dev", Tech.Remix, "React Router (framework mode)"),
                 })
        {
            if (!p.Has(dependency)) continue;
            yield return new DetectionCandidate(tech, name, TechFamily.Node, 92, false, "", [$"\"{dependency}\" in package.json"], NodeFacts.Common(facts),
                $"{name} is recognised, but AWID has no generator for it yet. Provide your own Dockerfile (AWID will use it), or wait for a later release.");
            yield break;   // one meta-framework is enough; the others in the same file are its parts
        }

        if (p.Has("next")) yield return Next(facts, p);
        if (p.Has("@nestjs/core")) yield return Nest(facts, p);
        if (p.Has("@angular/core") && facts.Has("angular.json")) yield return Angular(facts, p);
        if (p.Has("react-scripts")) yield return Spa(facts, p, Tech.CreateReactApp, "Create React App (React)", 85, "react-scripts", "build", "\"react-scripts\" in package.json");
        if (p.Has("@vue/cli-service")) yield return Spa(facts, p, Tech.VueCli, "Vue CLI (Vue)", 85, "@vue/cli-service", "dist", "\"@vue/cli-service\" in package.json");
        if (p.Has("vite") && !p.HasAny("next", "@nestjs/core", "react-scripts", "@vue/cli-service")) yield return Vite(facts, p);

        var server = ServerFrameworks.FirstOrDefault(p.Has);
        if (server is not null && (p.Script("start") is not null || p.Main is not null || facts.HasAny("server.js", "index.js", "app.js", "server.ts", "index.ts", "app.ts")))
            yield return NodeServer(facts, p, server);

        if (server is null && !p.HasAny("next", "@nestjs/core", "react-scripts", "@vue/cli-service", "vite", "@angular/core") && (p.Script("start") is not null || p.Main is not null))
            yield return NodeApp(facts, p);
    }

    // ---- Next.js ---------------------------------------------------------------------------------------------------------------------------------

    private static readonly Regex Standalone = new(@"output\s*:\s*['""]standalone['""]", RegexOptions.Compiled);

    private static DetectionCandidate Next(DirectoryFacts facts, PackageJsonFacts p)
    {
        var evidence = new List<string> { "\"next\" in package.json" };
        var config = new[] { "next.config.js", "next.config.mjs", "next.config.ts", "next.config.cjs" }.FirstOrDefault(facts.Has);
        if (config is not null) evidence.Add(config);
        if (p.Script("build") is { } build && build.Contains("next build", StringComparison.Ordinal)) evidence.Add("build script: next build");

        var router = (facts.HasDirectory("app") || facts.HasDirectory("src") && Directory.Exists(Path.Combine(facts.Path, "src", "app"))) ? "App Router"
            : (facts.HasDirectory("pages") || Directory.Exists(Path.Combine(facts.Path, "src", "pages"))) ? "Pages Router" : null;
        if (router is not null) evidence.Add(router);

        bool? standalone = config is null ? false : facts.ReadText(config) is { } text ? Standalone.IsMatch(text) : null;

        string? health = null, source = null;
        foreach (var route in new[] { "app/api/health/route", "src/app/api/health/route", "pages/api/health", "src/pages/api/health", "app/api/healthz/route", "src/app/api/healthz/route" })
            if (new[] { ".ts", ".tsx", ".js", ".jsx", ".mjs" }.Any(ext => File.Exists(Path.Combine(facts.Path, route + ext))))
            {
                health = route.Contains("healthz") ? "/api/healthz" : "/api/health";
                source = $"found: {route}";
                break;
            }
        foreach (var route in new[] { "app/health/route", "src/app/health/route", "pages/health", "src/pages/health" })
            if (health is null && new[] { ".ts", ".tsx", ".js", ".jsx" }.Any(ext => File.Exists(Path.Combine(facts.Path, route + ext))))
            {
                health = "/health";
                source = $"found: {route}";
            }
        if (health is null) { health = "/"; source = "assumed: the home page (add app/api/health/route.ts for a lighter check)"; }

        var warnings = new List<string>();
        if (standalone == false)
            warnings.Add("next.config does not set output: 'standalone', so the image carries all of node_modules and is much larger. Add output: 'standalone' to next.config for a small image; AWID never edits your code.");

        var details = NodeFacts.Common(facts, new ProjectDetails
        {
            FrameworkLabel = router is null ? "Next.js" : $"Next.js ({router})",
            NextStandalone = standalone,
            HealthPath = health,
            HealthPathSource = source,
            PublicBuildVariables = NodeFacts.PublicBuildVariables(facts, "NEXT_PUBLIC_", @"process\.env\.(?<name>NEXT_PUBLIC_[A-Z0-9_]+)"),
            Warnings = warnings,
        });
        return new DetectionCandidate(Tech.NextJs, "Next.js", TechFamily.Node, 95, true, "", evidence, details);
    }

    // ---- NestJS ----------------------------------------------------------------------------------------------------------------------------------

    private static readonly Regex NestEntry = new(@"""entryFile""\s*:\s*""(?<f>[^""]+)""", RegexOptions.Compiled);
    private static readonly Regex NestHealth = new(@"@(?:Controller|Get)\(\s*['""]/?(?<p>(?:api/)?health[a-z]*)['""]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static DetectionCandidate Nest(DirectoryFacts facts, PackageJsonFacts p)
    {
        var evidence = new List<string> { "\"@nestjs/core\" in package.json" };
        if (facts.Has("nest-cli.json")) evidence.Add("nest-cli.json");

        var entry = "main";
        if (facts.ReadText("nest-cli.json") is { } cli && NestEntry.Match(cli) is { Success: true } m) entry = m.Groups["f"].Value.Replace('\\', '/');
        var startFile = $"dist/{entry}.js";

        string? health = null;
        foreach (var file in facts.SourceFiles([".ts"], 250, 5, "src"))
            if (DirectoryFacts.ReadFile(file) is { } text && NestHealth.Match(text) is { Success: true } hm) { health = "/" + hm.Groups["p"].Value.ToLowerInvariant(); break; }

        var details = NodeFacts.Common(facts, new ProjectDetails
        {
            FrameworkLabel = "NestJS",
            StartFile = startFile,
            HealthPath = health ?? "/",
            HealthPathSource = health is null ? "assumed: the root route (a NestJS app has no health route by default; @nestjs/terminus adds one)" : "found in the source",
            NeedsHealthEndpoint = health is null,
            Warnings = p.Script("build") is null ? ["package.json has no build script: AWID runs 'nest build'."] : [],
        });
        return new DetectionCandidate(Tech.NestJs, "NestJS", TechFamily.Node, 90, true, "", evidence, details);
    }

    // ---- Angular ---------------------------------------------------------------------------------------------------------------------------------

    private static DetectionCandidate Angular(DirectoryFacts facts, PackageJsonFacts p)
    {
        var evidence = new List<string> { "\"@angular/core\" in package.json", "angular.json" };
        var ssr = p.HasAny("@angular/ssr", "@nguniversal/express-engine", "@angular/platform-server");
        if (ssr)
        {
            evidence.Add("server-side rendering packages in package.json");
            return new DetectionCandidate(Tech.AngularSsr, "Angular (server-side rendering)", TechFamily.Node, 92, false, "", evidence, NodeFacts.Common(facts),
                "Angular with server-side rendering needs a Node server image; AWID has no generator for it yet. Provide your own Dockerfile (AWID will use it).");
        }

        string? output = null;
        try
        {
            using var doc = JsonDocument.Parse(facts.ReadText("angular.json", 2 * 1024 * 1024) ?? "{}", new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.TryGetProperty("projects", out var projects) && projects.ValueKind == JsonValueKind.Object)
            {
                foreach (var project in projects.EnumerateObject())
                {
                    JsonElement build = default;
                    var found = project.Value.TryGetProperty("architect", out var architect) && architect.TryGetProperty("build", out build)
                                || project.Value.TryGetProperty("targets", out var targets) && targets.TryGetProperty("build", out build);
                    if (!found || !build.TryGetProperty("options", out var options) || !options.TryGetProperty("outputPath", out var outputPath)) continue;

                    var builder = build.TryGetProperty("builder", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() ?? "" : "";
                    if (outputPath.ValueKind == JsonValueKind.String)
                    {
                        var path = outputPath.GetString()!.TrimEnd('/');
                        output = builder.EndsWith(":application", StringComparison.Ordinal) ? path + "/browser" : path;
                    }
                    else if (outputPath.ValueKind == JsonValueKind.Object && outputPath.TryGetProperty("base", out var baseDir) && baseDir.ValueKind == JsonValueKind.String)
                    {
                        var browser = outputPath.TryGetProperty("browser", out var br) && br.ValueKind == JsonValueKind.String ? br.GetString()! : "browser";
                        output = browser.Length == 0 ? baseDir.GetString()!.TrimEnd('/') : baseDir.GetString()!.TrimEnd('/') + "/" + browser;
                    }
                    if (output is not null) { evidence.Add($"build output: {output}"); break; }
                }
            }
        }
        catch (JsonException) { /* an unreadable angular.json is a warning below */ }

        var warnings = new List<string>();
        if (output is null) warnings.Add("The build output folder could not be read from angular.json; check the 'outputPath' of the build target.");
        var details = NodeFacts.Common(facts, new ProjectDetails
        {
            FrameworkLabel = "Angular",
            OutputDir = output,
            HealthPath = "/",
            HealthPathSource = "the single-page app's index page",
            PublicBuildVariables = [],
            Warnings = warnings,
        });
        return new DetectionCandidate(Tech.Angular, "Angular", TechFamily.Node, 90, true, "", evidence, details);
    }

    // ---- Vite, Create React App, Vue CLI --------------------------------------------------------------------------------------------------------

    private static readonly Regex ViteOutDir = new(@"outDir\s*:\s*['""](?<d>[^'""]+)['""]", RegexOptions.Compiled);

    private static DetectionCandidate Vite(DirectoryFacts facts, PackageJsonFacts p)
    {
        var label = p.Has("react") ? "React" : p.Has("vue") ? "Vue" : p.Has("svelte") ? "Svelte" : p.Has("preact") ? "Preact" : p.Has("solid-js") ? "Solid" : p.Has("lit") ? "Lit" : null;
        var evidence = new List<string> { "\"vite\" in package.json" };
        var config = new[] { "vite.config.ts", "vite.config.js", "vite.config.mjs", "vite.config.mts", "vite.config.cjs" }.FirstOrDefault(facts.Has);
        if (config is not null) evidence.Add(config);
        if (label is not null) evidence.Add($"\"{label.ToLowerInvariant()}\" in package.json");

        var output = "dist";
        if (config is not null && facts.ReadText(config) is { } text && ViteOutDir.Match(text) is { Success: true } m) output = m.Groups["d"].Value.Trim('/');

        var warnings = new List<string>();
        if (p.Script("build") is null) warnings.Add("package.json has no 'build' script: AWID runs 'vite build'.");
        if ((config is not null && facts.ReadText(config) is { } cfg && Regex.IsMatch(cfg, @"\bssr\s*:")) || p.Scripts.Values.Any(v => v.Contains("--ssr", StringComparison.Ordinal)))
            warnings.Add("Server-side rendering indicators found. AWID serves the static client build only; for SSR provide your own Dockerfile.");

        var details = NodeFacts.Common(facts, new ProjectDetails
        {
            FrameworkLabel = label is null ? "Vite" : $"Vite ({label})",
            OutputDir = output,
            HealthPath = "/",
            HealthPathSource = "the single-page app's index page",
            PublicBuildVariables = NodeFacts.PublicBuildVariables(facts, "VITE_", @"import\.meta\.env\.(?<name>VITE_[A-Z0-9_]+)"),
            Warnings = warnings,
        });
        return new DetectionCandidate(Tech.Vite, label is null ? "Vite" : $"Vite ({label})", TechFamily.Node, 80, true, "", evidence, details);
    }

    private static DetectionCandidate Spa(DirectoryFacts facts, PackageJsonFacts p, string tech, string display, int score, string dependency, string outputDir, string evidence)
    {
        var prefix = tech == Tech.CreateReactApp ? "REACT_APP_" : "VUE_APP_";
        var pattern = tech == Tech.CreateReactApp ? @"process\.env\.(?<name>REACT_APP_[A-Z0-9_]+)" : @"process\.env\.(?<name>VUE_APP_[A-Z0-9_]+)";
        var details = NodeFacts.Common(facts, new ProjectDetails
        {
            FrameworkLabel = display,
            OutputDir = outputDir,
            HealthPath = "/",
            HealthPathSource = "the single-page app's index page",
            PublicBuildVariables = NodeFacts.PublicBuildVariables(facts, prefix, pattern),
            Warnings = p.Script("build") is null ? ["package.json has no 'build' script."] : [],
        });
        return new DetectionCandidate(tech, display, TechFamily.Node, score, true, "", [evidence], details);
    }

    // ---- Node servers ----------------------------------------------------------------------------------------------------------------------------

    private static readonly Regex NodeStart = new(@"^\s*(?:cross-env\s+\S+\s+)?node\s+(?:--\S+\s+)*(?<file>[^\s&;|]+)", RegexOptions.Compiled);

    private static (string? File, string? Source) StartFileOf(DirectoryFacts facts, PackageJsonFacts p)
    {
        if (p.Script("start") is { } start && NodeStart.Match(start) is { Success: true } m) return (m.Groups["file"].Value.Replace('\\', '/').TrimStart('.', '/'), "the start script");
        if (p.Main is { Length: > 0 } main) return (main.Replace('\\', '/').TrimStart('.', '/'), "\"main\" in package.json");
        foreach (var f in new[] { "server.js", "index.js", "app.js" }) if (facts.Has(f)) return (f, f);
        return (null, null);
    }

    private static DetectionCandidate NodeServer(DirectoryFacts facts, PackageJsonFacts p, string framework)
    {
        var (file, source) = StartFileOf(facts, p);
        var evidence = new List<string> { $"\"{framework}\" in package.json" };
        if (source is not null) evidence.Add($"start file from {source}: {file}");

        var health = NodeFacts.FindHealthRoute(facts);
        var warnings = new List<string>();
        if (file is null) warnings.Add("The file Node should run could not be determined from the start script or \"main\"; the image will run 'npm start'.");
        if (NodeFacts.UsesTypeScript(facts) && p.Script("build") is null) warnings.Add("TypeScript project without a 'build' script: AWID cannot compile it.");

        var details = NodeFacts.Common(facts, new ProjectDetails
        {
            FrameworkLabel = framework,
            StartFile = file,
            HealthPath = health ?? "/",
            HealthPathSource = health is null ? "assumed: the root route (no health route found in the source)" : "found in the source",
            NeedsHealthEndpoint = health is null,
            Warnings = warnings,
        });
        return new DetectionCandidate(Tech.NodeServer, $"Node.js ({framework})", TechFamily.Node, 65, true, "", evidence, details);
    }

    private static DetectionCandidate NodeApp(DirectoryFacts facts, PackageJsonFacts p)
    {
        var (file, source) = StartFileOf(facts, p);
        var evidence = new List<string> { p.Script("start") is not null ? "a 'start' script in package.json" : "\"main\" in package.json" };
        if (source is not null) evidence.Add($"start file from {source}: {file}");

        var health = NodeFacts.FindHealthRoute(facts);
        var details = NodeFacts.Common(facts, new ProjectDetails
        {
            FrameworkLabel = "Node.js",
            StartFile = file,
            HealthPath = health ?? "/",
            HealthPathSource = health is null ? "assumed: the root route" : "found in the source",
            NeedsHealthEndpoint = health is null,
            Warnings = ["AWID could not tell whether this Node.js application serves HTTP. It must listen on the port AWID gives it (the PORT variable) and answer the health path."],
        });
        return new DetectionCandidate(Tech.NodeApp, "Node.js application", TechFamily.Node, 40, true, "", evidence, details);
    }
}
