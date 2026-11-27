using System.Text.RegularExpressions;

namespace Awid.Cli.Deploy.Init.Detection;

/// <summary>ASP.NET Core (MVC, Razor Pages, minimal APIs, Web API) and Blazor (WebAssembly and server). Reads project files and a bounded amount of C#; runs nothing.</summary>
public sealed class DotNetDetector : IProjectDetector
{
    private static readonly Regex MapHealthChecks = new(@"(?:MapHealthChecks|UseHealthChecks)\(\s*""(?<p>[^""]+)""", RegexOptions.Compiled);
    private static readonly Regex MapGetHealth = new(@"Map(?:Get|Methods)\(\s*""(?<p>/?(?:api/)?health[a-z]*)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Framework = new(@"^net(?:coreapp)?(?<major>\d+)(?:\.\d+)?(?<platform>-[a-z]+.*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public IEnumerable<DetectionCandidate> Detect(DirectoryFacts facts)
    {
        var projects = facts.Csprojs;
        if (projects.Count == 0) yield break;

        // A hosted Blazor WebAssembly app is published WITH its server project: the client project alone is not what to deploy.
        var referencedByWebProject = projects.Where(p => string.Equals(p.Sdk, "Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase))
            .SelectMany(p => p.ProjectReferences).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var project in projects)
        {
            var isWeb = string.Equals(project.Sdk, "Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase);
            var isWasm = string.Equals(project.Sdk, "Microsoft.NET.Sdk.BlazorWebAssembly", StringComparison.OrdinalIgnoreCase);
            if (!isWeb && !isWasm) continue;
            if (isWasm && referencedByWebProject.Contains(project.FullPath)) continue;

            var evidence = new List<string> { $"{project.RelativePath}: Sdk=\"{project.Sdk}\"" };
            var warnings = new List<string>();

            var (major, tfm) = HighestFramework(project, warnings);
            var assembly = project.AssemblyName ?? Path.GetFileNameWithoutExtension(project.RelativePath);
            var projectDirectory = DirectoryFacts.Load(Path.GetDirectoryName(project.FullPath)!, facts.Path);

            if (isWasm)
            {
                evidence.Add("Blazor WebAssembly (static files, no server)");
                var wasm = new ProjectDetails
                {
                    FrameworkLabel = "Blazor WebAssembly",
                    ProjectFile = project.RelativePath, TargetFramework = tfm, RuntimeMajor = major, AssemblyName = assembly,
                    OutputDir = "wwwroot", HealthPath = "/", HealthPathSource = "the app's index page", Warnings = warnings,
                };
                yield return new DetectionCandidate(Tech.BlazorWasm, "Blazor WebAssembly", TechFamily.DotNet, 88, true, project.RelativeDirectory, evidence, wasm);
                continue;
            }

            // What kind of web app, and does it declare a health route? A bounded read of Program.cs and the other C# files at the top of the project.
            var text = string.Join('\n', new[] { "Program.cs", "Startup.cs" }.Select(f => projectDirectory.ReadText(f)).Where(t => t is not null));
            foreach (var file in projectDirectory.SourceFiles([".cs"], 120, 3))
                if (DirectoryFacts.ReadFile(file, 128 * 1024) is { } more) text += "\n" + more;

            var blazorServer = text.Contains("AddRazorComponents", StringComparison.Ordinal) || text.Contains("MapRazorComponents", StringComparison.Ordinal) ||
                               text.Contains("AddServerSideBlazor", StringComparison.Ordinal) || text.Contains("MapBlazorHub", StringComparison.Ordinal);
            var mvc = text.Contains("AddControllersWithViews", StringComparison.Ordinal) || text.Contains("AddRazorPages", StringComparison.Ordinal) || text.Contains("MapRazorPages", StringComparison.Ordinal);
            var api = text.Contains("AddControllers(", StringComparison.Ordinal) || text.Contains("MapControllers", StringComparison.Ordinal);
            var minimal = text.Contains(".MapGet(", StringComparison.Ordinal) || text.Contains(".MapPost(", StringComparison.Ordinal);

            string? health = null;
            if (MapHealthChecks.Match(text) is { Success: true } hc) health = hc.Groups["p"].Value;
            else if (MapGetHealth.Match(text) is { Success: true } hg) health = hg.Groups["p"].Value;
            if (health is not null && !health.StartsWith('/')) health = "/" + health;

            var hasRootPage = blazorServer || mvc;
            string tech = Tech.AspNet, label;
            if (blazorServer) { tech = Tech.BlazorServer; label = "Blazor (server)"; evidence.Add("Blazor components registered in Program.cs"); }
            else if (mvc) label = "ASP.NET Core (MVC / Razor Pages)";
            else if (api) label = "ASP.NET Core Web API";
            else if (minimal) label = "ASP.NET Core (minimal API)";
            else label = "ASP.NET Core";

            var needsHealth = health is null && !hasRootPage;
            if (needsHealth)
                warnings.Add("No health route found, and this app has no home page. Add one, for example: app.MapGet(\"/health\", () => \"ok\"); AWID never edits your code.");
            var details = new ProjectDetails
            {
                FrameworkLabel = label,
                ProjectFile = project.RelativePath, TargetFramework = tfm, RuntimeMajor = major, AssemblyName = assembly,
                HealthPath = health ?? (hasRootPage ? "/" : "/health"),
                HealthPathSource = health is not null ? "found in the source" : hasRootPage ? "assumed: the home page" : "assumed: '/health' (you must add it)",
                NeedsHealthEndpoint = needsHealth,
                Warnings = warnings,
            };
            yield return new DetectionCandidate(tech, label, TechFamily.DotNet, 90, true, project.RelativeDirectory, evidence, details);
        }
    }

    private static (int? Major, string? Tfm) HighestFramework(CsprojFacts project, List<string> warnings)
    {
        int? best = null;
        string? bestTfm = null;
        foreach (var tfm in project.TargetFrameworks)
        {
            var m = Framework.Match(tfm);
            if (!m.Success || !int.TryParse(m.Groups["major"].Value, out var major)) continue;
            if (m.Groups["platform"].Success && m.Groups["platform"].Value.Contains("windows", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Target framework {tfm} is Windows-specific and cannot run in a Linux container.");
                continue;
            }
            if (best is null || major > best) { best = major; bestTfm = tfm; }
        }

        if (best is null) warnings.Add("The target framework could not be read from the project file.");
        else if (best < 8) warnings.Add($"{bestTfm} is out of support. AWID can build it, but consider upgrading to a current .NET.");
        return (best, bestTfm);
    }
}

/// <summary>A folder with an <c>index.html</c> and no build: HTML, CSS and JavaScript served as they are.</summary>
public sealed class StaticSiteDetector : IProjectDetector
{
    public IEnumerable<DetectionCandidate> Detect(DirectoryFacts facts)
    {
        if (!facts.Has("index.html")) yield break;

        var evidence = new List<string> { "index.html" };
        var assets = facts.Files.Count(f => f.EndsWith(".css", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".js", StringComparison.OrdinalIgnoreCase));
        if (assets > 0) evidence.Add($"{assets} CSS/JavaScript file(s)");

        yield return new DetectionCandidate(Tech.Static, "Static website", TechFamily.Static, 70, true, "", evidence, new ProjectDetails
        {
            FrameworkLabel = "Static website (HTML, CSS, JavaScript)",
            OutputDir = ".",
            HealthPath = "/",
            HealthPathSource = "the index page",
        });
    }
}
