namespace Awid.Cli.Deploy.Init.Detection;

public enum TechFamily { Node, Static, DotNet, Java, Php, Python, Ruby, Go }

/// <summary>The identifiers of the technologies AWID recognises. A template exists for the ones <see cref="DetectionCandidate.Supported"/> says so; the rest are recognised only to explain themselves.</summary>
public static class Tech
{
    public const string NextJs = "nextjs", NestJs = "nestjs", NodeServer = "node-server", NodeApp = "node-app", Vite = "vite", CreateReactApp = "create-react-app", VueCli = "vue-cli",
        Angular = "angular", AngularSsr = "angular-ssr", Static = "static", AspNet = "aspnet", BlazorWasm = "blazor-wasm", BlazorServer = "blazor-server",
        Nuxt = "nuxt", Remix = "remix", SvelteKit = "sveltekit", Astro = "astro",
        SpringBoot = "spring-boot", Quarkus = "quarkus", Java = "java", Laravel = "laravel", Symfony = "symfony", Php = "php",
        Django = "django", Flask = "flask", FastApi = "fastapi", Python = "python", Rails = "rails", Go = "go";
}

/// <summary>Everything a template needs to know about the project that detection could read. Every field is optional: a template uses what it has and says what it assumed.</summary>
public sealed record ProjectDetails
{
    // ---- Node family ------------------------------------------------------------------------------------------------------------------------
    public string? PackageManager { get; init; }
    public string? PackageManagerSource { get; init; }

    /// <summary>True when a lockfile was found: the image can then install exactly what the lockfile says (<c>npm ci</c>, <c>--frozen-lockfile</c>).</summary>
    public bool HasLockfile { get; init; }

    /// <summary>Yarn 2+ ("berry"): installed and run through Corepack with different flags from Yarn 1.</summary>
    public bool YarnBerry { get; init; }
    public int? NodeMajor { get; init; }
    public bool TypeScript { get; init; }
    public string? BuildScript { get; init; }
    public string? StartScript { get; init; }

    /// <summary>The file <c>node</c> runs in production, when it could be read from the start script or the framework's convention (<c>dist/main.js</c>).</summary>
    public string? StartFile { get; init; }

    /// <summary>For a static build: the folder the build writes, relative to the project folder (<c>dist</c>, <c>build</c>, <c>dist/app/browser</c>).</summary>
    public string? OutputDir { get; init; }

    public string? FrameworkLabel { get; init; }
    public bool? NextStandalone { get; init; }

    /// <summary>Names (never values) of <c>NEXT_PUBLIC_*</c>-style variables the project uses. They are compiled into browser code at BUILD time.</summary>
    public IReadOnlyList<string> PublicBuildVariables { get; init; } = [];

    // ---- .NET -------------------------------------------------------------------------------------------------------------------------------
    /// <summary>The project file to publish, relative to the project folder where AWID was started (forward slashes).</summary>
    public string? ProjectFile { get; init; }
    public string? TargetFramework { get; init; }
    public int? RuntimeMajor { get; init; }
    public string? AssemblyName { get; init; }

    // ---- other languages ------------------------------------------------------------------------------------------------------------------
    /// <summary>Python: <c>requirements.txt</c> or <c>pyproject.toml</c> (what the image installs from); null when neither can be used.</summary>
    public string? DependencyFile { get; init; }

    /// <summary>The language/runtime version the project asks for (Python "3.12", Go "1.22", Java "21", PHP "8.3", Ruby "3.3"); null when it says nothing.</summary>
    public string? RuntimeVersion { get; init; }

    /// <summary>What to run or build: Python "module:app", Go package path ("./cmd/api").</summary>
    public string? Entry { get; init; }

    /// <summary>Java: "maven" or "gradle".</summary>
    public string? BuildTool { get; init; }
    public bool HasWrapper { get; init; }
    public bool GradleKotlin { get; init; }

    /// <summary>Go: a port the app listens on without reading PORT.</summary>
    public int? FixedPort { get; init; }

    /// <summary>PHP: extensions the project requires (<c>ext-*</c> in composer.json).</summary>
    public IReadOnlyList<string> PhpExtensions { get; init; } = [];

    // ---- common -----------------------------------------------------------------------------------------------------------------------------
    /// <summary>A path the app answers with a 2xx status, when one could be found or assumed. AWID needs one: an update whose health check fails is rolled back.</summary>
    public string? HealthPath { get; init; }

    /// <summary>Where <see cref="HealthPath"/> came from, in words ("found in Program.cs", "assumed: the root page").</summary>
    public string? HealthPathSource { get; init; }

    /// <summary>True when no health endpoint was found and the app probably has no page at "/" either (an API): the developer has to add one.</summary>
    public bool NeedsHealthEndpoint { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record DetectionCandidate(
    string Tech,
    string DisplayName,
    TechFamily Family,
    int Score,
    bool Supported,
    string ProjectDir,
    IReadOnlyList<string> Evidence,
    ProjectDetails Details,
    string? UnsupportedReason = null)
{
    /// <summary>"Next.js" or "Next.js in apps/web".</summary>
    public string Label => ProjectDir.Length == 0 ? DisplayName : $"{DisplayName} in {ProjectDir}";
}

public enum DetectionStatus
{
    /// <summary>One technology, chosen.</summary>
    Detected,

    /// <summary>Several technologies fit equally well; the developer must say which (<c>--tech</c>).</summary>
    Ambiguous,

    /// <summary>Recognised, but AWID has no generator for it yet.</summary>
    RecognizedUnsupported,

    /// <summary>The folder itself holds no project, but sub-folders do: the developer must run init inside one of them.</summary>
    NestedProjects,

    /// <summary>A workspace root (npm/pnpm/yarn workspaces, Turborepo, Nx): its apps cannot be built from the root without a hand-written Dockerfile.</summary>
    Monorepo,

    NotFound,
}

public sealed record DetectionOutcome(
    DetectionStatus Status,
    DetectionCandidate? Chosen,
    IReadOnlyList<DetectionCandidate> Candidates,
    IReadOnlyList<DetectionCandidate> Nested,
    string? ExistingDockerfile,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string> FilesFound);
