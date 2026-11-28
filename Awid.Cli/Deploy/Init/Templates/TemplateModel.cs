using Awid.Cli.Deploy.Init.Detection;

namespace Awid.Cli.Deploy.Init.Templates;

/// <summary>A runtime variable the application is known to need, and why. Shown after init; never written anywhere with a value.</summary>
public sealed record RequiredVariable(string Name, string Why);

/// <summary>What init writes for one project: the Dockerfile, the .dockerignore, and the settings and explanations that go with them.</summary>
public sealed record GeneratedProject(
    string Tech,
    string TemplateName,
    string Dockerfile,
    string DockerIgnore,
    int Port,
    string HealthPath,
    int MemoryMb,
    double CpuCores,
    IReadOnlyList<string> PublicBuildVariables,
    IReadOnlyList<string> Explanations,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<RequiredVariable> RuntimeVariables);

/// <summary>Why a project cannot be turned into a Dockerfile (for example an unsupported package manager). The message is shown to the developer as it is.</summary>
public sealed class TemplateException(string message) : Exception(message);

public interface IDockerfileTemplate
{
    /// <summary>The <see cref="Tech"/> values this template serves.</summary>
    IReadOnlyList<string> Technologies { get; }

    GeneratedProject Generate(DetectionCandidate project, TemplateContext context);
}

/// <summary>The choices around a template that are not about the project itself.</summary>
/// <param name="ProjectRoot">The folder init runs in (the Docker build context). Templates read from it only to answer small questions such as "which port does the server listen on".</param>
public sealed record TemplateContext(int Port = 8080, string? ProjectRoot = null)
{
    public const string Version = "1";
}

public static class DockerfileTemplates
{
    private static readonly IReadOnlyList<IDockerfileTemplate> All = [new NodeTemplates(), new SpaTemplates(), new DotNetTemplates(), new PythonTemplates(), new GoTemplates(), new JavaTemplates(), new PhpTemplates(), new RubyTemplates()];

    public static IDockerfileTemplate? For(string tech) => All.FirstOrDefault(t => t.Technologies.Contains(tech));

    public static GeneratedProject Generate(DetectionCandidate project, TemplateContext? context = null) =>
        (For(project.Tech) ?? throw new TemplateException($"AWID has no Dockerfile generator for {project.DisplayName} yet.")).Generate(project, context ?? new TemplateContext());
}

/// <summary>The Docker images the templates start from, in one place.</summary>
internal static class BaseImages
{
    /// <summary>Node majors AWID builds with. Older ones are out of support; newer ones are not assumed to exist.</summary>
    private static readonly int[] NodeMajors = [20, 22, 24];

    public static (int Major, string? Warning) Node(int? requested)
    {
        if (requested is null) return (22, null);
        if (NodeMajors.Contains(requested.Value)) return (requested.Value, null);
        if (requested < NodeMajors[0]) return (NodeMajors[0], $"The project asks for Node {requested}, which is out of support; the image uses Node {NodeMajors[0]}.");
        var nearest = NodeMajors.Where(m => m <= requested).Max();
        return (nearest, $"The project asks for Node {requested}; the image uses Node {nearest} (the newest AWID builds with).");
    }

    public static string NodeImage(int major) => $"node:{major}-bookworm-slim";

    /// <summary>nginx that runs without root, listens on 8080 and writes only to /tmp: the one image that works under the Runtime's restrictions.</summary>
    public const string Nginx = "nginxinc/nginx-unprivileged:1.27-alpine";
}

/// <summary>The shell commands of the Node package managers, so a template never hard-codes one.</summary>
internal sealed record PackageManager(string Name, bool HasLockfile, bool YarnBerry)
{
    public static PackageManager From(ProjectDetails d)
    {
        var name = d.PackageManager ?? "npm";
        if (name == "bun") throw new TemplateException("A bun lockfile was found. AWID's Node templates support npm, pnpm and yarn; use one of them, or provide your own Dockerfile.");
        return new PackageManager(name, d.HasLockfile, d.YarnBerry);
    }

    /// <summary>Corepack installs the exact pnpm or Yarn the project pins. It is part of the Node images.</summary>
    public string Prepare => Name is "pnpm" || (Name == "yarn" && YarnBerry) ? "corepack enable && " : "";

    /// <summary>The COPY line for the files that decide the dependency tree (before the sources, so the install layer is cached).</summary>
    public string CopyManifests => Name switch
    {
        "pnpm" => "COPY package.json pnpm-lock.yaml* .npmrc* ./",
        "yarn" => YarnBerry ? "COPY package.json yarn.lock* .yarnrc.yml* ./" : "COPY package.json yarn.lock* ./",
        _ => "COPY package.json package-lock.json* npm-shrinkwrap.json* .npmrc* ./",
    };

    public string Install => Name switch
    {
        "pnpm" => Prepare + (HasLockfile ? "pnpm install --frozen-lockfile" : "pnpm install"),
        "yarn" when YarnBerry => Prepare + (HasLockfile ? "yarn install --immutable" : "yarn install"),
        "yarn" => HasLockfile ? "yarn install --frozen-lockfile" : "yarn install",
        _ => HasLockfile ? "npm ci" : "npm install",
    };

    /// <summary>Runs a package binary that is not a script of the project (<c>npx</c> and its equivalents).</summary>
    public string Exec(string command) => Name switch
    {
        "pnpm" => $"{Prepare}pnpm exec {command}",
        "yarn" => YarnBerry ? $"{Prepare}yarn {command}" : $"yarn {command}",
        _ => $"npx {command}",
    };

    public string Run(string script) => Name switch
    {
        "pnpm" => $"{Prepare}pnpm run {script}",
        "yarn" => YarnBerry ? $"{Prepare}yarn run {script}" : $"yarn run {script}",
        _ => $"npm run {script}",
    };

    /// <summary>Removes development dependencies after the build; null where it cannot be done safely.</summary>
    public string? PruneDevelopment => Name switch
    {
        "pnpm" => Prepare + "pnpm prune --prod",
        "yarn" when !YarnBerry => "yarn install --production --frozen-lockfile --ignore-scripts --prefer-offline",
        "yarn" => null,
        _ => "npm prune --omit=dev",
    };
}

/// <summary>The default .dockerignore files: they keep the usual dependency folders, git history and credential files out of the build context.</summary>
internal static class DockerIgnoreTemplates
{
    private const string Common = """
        # Version control and editor state
        .git
        .gitignore
        .vscode
        .idea
        **/.DS_Store

        # Credentials and local configuration: never part of an image.
        # (Public build-time values go in awid.toml [build.args]; runtime values with 'awid deploy env'.)
        **/.env
        **/.env.*
        !**/.env.example
        !**/.env.sample
        **/*.pem
        **/*.key
        **/*.p12
        **/*.pfx
        **/id_rsa*
        **/credentials.json
        **/service-account*.json

        # AWID and Docker files themselves
        Dockerfile
        Dockerfile.*
        .dockerignore
        awid.toml

        # Logs
        **/*.log
        """;

    public static string ForNode() => Common + """


        # Dependencies and build output are produced inside the image
        **/node_modules
        .next
        .nuxt
        dist
        build
        coverage
        .turbo
        .angular
        **/npm-debug.log*
        """;

    public static string ForDotNet() => Common + """


        # Build output is produced inside the image
        **/node_modules
        **/bin
        **/obj
        .vs
        **/*.user
        **/*.suo
        **/TestResults
        """;

    public static string ForStatic() => Common + """


        # Not part of the website
        README.md
        LICENSE
        package.json
        package-lock.json
        **/node_modules
        """;

    public static string ForPython() => Common + """


        # Virtual environments, caches and test state
        **/__pycache__
        **/*.pyc
        .venv
        venv
        .tox
        .mypy_cache
        .pytest_cache
        .ruff_cache
        *.egg-info
        """;

    public static string ForGo() => Common + """


        # Build output is produced inside the image
        bin
        *.test
        *.out
        """;

    // .mvn and gradle/ (the wrappers) are NOT ignored: the build needs them.
    public static string ForJava() => Common + """


        # Build output is produced inside the image
        target
        build
        .gradle
        *.iml
        out
        """;

    public static string ForPhp() => Common + """


        # Dependencies are installed inside the image; local runtime state is not part of it
        vendor
        node_modules
        # Cached manifests list the DEVELOPMENT packages of this machine; the image installs production dependencies only
        bootstrap/cache/*.php
        public/hot
        storage/logs/*
        storage/framework/cache/*
        storage/framework/sessions/*
        storage/framework/views/*
        var/cache
        var/log
        """;

    /// <summary>
    /// Symfony reads its committed <c>.env</c> at run time (it holds defaults and no secrets, by Symfony's own rule), so only the machine-local files are kept out. Everything else is the PHP list.
    /// </summary>
    public static string ForSymfony() =>
        string.Join("\n", ForPhp().Replace("\r\n", "\n").Split('\n').Where(l => l != "**/.env" && l != "**/.env.*" && l != "!**/.env.example" && l != "!**/.env.sample"))
        + "\n**/.env.local\n**/.env.*.local\n**/.env.local.php";

    public static string ForRuby() => Common + """


        # Dependencies and local runtime state are not part of the image
        .bundle
        vendor/bundle
        log/*
        tmp/*
        storage/*.sqlite3
        storage/*.sqlite3-*
        node_modules
        db/*.sqlite3
        db/*.sqlite3-*
        public/assets
        """;
}
