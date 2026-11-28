using System.Text.RegularExpressions;

namespace Awid.Cli.Deploy.Init.Detection;

/// <summary>Shared helpers of the server-side language detectors: small, bounded questions answered from a project's own files (never by running anything).</summary>
internal static class ServerFacts
{
    public static readonly string[] HealthWords = ["health", "healthz", "healthcheck", "health-check", "ping", "up", "ready", "readyz", "status"];

    /// <summary>The first route-looking string literal in <paramref name="text"/> that names a health route (<c>"/health"</c>, <c>'/api/healthz'</c>), or null.</summary>
    public static string? FindHealthRoute(string text)
    {
        foreach (Match m in Regex.Matches(text, @"[""'](?<p>/(?:api/|v1/)?(?:health|healthz|healthcheck|health-check|ping|up|readyz?|status)/?)[""']", RegexOptions.IgnoreCase))
            return m.Groups["p"].Value.TrimEnd('/') is { Length: > 0 } path ? path : "/";
        return null;
    }

    public static string ReadAll(DirectoryFacts facts, IEnumerable<string> relative, long maxBytes = 128 * 1024)
    {
        var text = new System.Text.StringBuilder();
        foreach (var file in relative)
            if (facts.ReadText(file, maxBytes) is { } t) text.Append(t).Append('\n');
        return text.ToString();
    }

    /// <summary>Source files of one extension under the folder, as paths relative to it (forward slashes), a bounded walk.</summary>
    public static List<string> Sources(DirectoryFacts facts, string extension, int maxFiles = 150, int maxDepth = 4) =>
        [.. facts.SourceFiles([extension], maxFiles, maxDepth).Select(f => System.IO.Path.GetRelativePath(facts.Path, f).Replace('\\', '/'))];

    /// <summary>"3.12" from "3.12.4", "python-3.11.4", "3.10"; null otherwise.</summary>
    public static string? MajorMinor(string? text)
    {
        if (text is null) return null;
        var m = Regex.Match(text, @"(?<!\d)(\d+)\.(\d+)");
        return m.Success ? $"{m.Groups[1].Value}.{m.Groups[2].Value}" : null;
    }
}

/// <summary>FastAPI, Flask and Django projects, found from their dependency files (<c>requirements.txt</c>, <c>pyproject.toml</c>) and the file that defines the application.</summary>
public sealed class PythonDetector : IProjectDetector
{
    public IEnumerable<DetectionCandidate> Detect(DirectoryFacts facts)
    {
        var requirements = facts.ReadText("requirements.txt", 1024 * 1024);
        var pyproject = facts.ReadText("pyproject.toml", 1024 * 1024);
        var dependencyText = ((requirements ?? "") + "\n" + (pyproject ?? "") + "\n" + (facts.ReadText("Pipfile", 1024 * 1024) ?? "")).ToLowerInvariant();
        var hasManifest = dependencyText.Trim().Length > 0 || facts.Has("manage.py");
        if (!hasManifest) yield break;

        var dependencyFile = requirements is not null ? "requirements.txt"
            : pyproject is not null && Regex.IsMatch(pyproject, @"^\[project\]", RegexOptions.Multiline) ? "pyproject.toml"
            : null;
        var unsupportedManager = dependencyFile is not null ? null
            : facts.Has("Pipfile") ? "Pipenv (Pipfile)" : pyproject?.Contains("[tool.poetry]", StringComparison.Ordinal) == true ? "Poetry" : facts.Has("uv.lock") ? "uv" : null;

        var version = ServerFacts.MajorMinor(facts.ReadText(".python-version")) ?? ServerFacts.MajorMinor(facts.ReadText("runtime.txt"));
        var sources = ServerFacts.Sources(facts, ".py");
        bool Has(string pattern) => Regex.IsMatch(dependencyText, @"(^|[\s""'\[,=<>~!])" + pattern + @"\b");

        var found = new List<(string Tech, string Name, int Score, string Marker)>();
        if (Has("fastapi")) found.Add((Tech.FastApi, "FastAPI", 90, "fastapi"));
        if (Has("django") || facts.Has("manage.py")) found.Add((Tech.Django, "Django", 90, facts.Has("manage.py") ? "manage.py" : "django"));
        if (Has("flask")) found.Add((Tech.Flask, "Flask", 85, "flask"));
        if (found.Count == 0) yield break;

        foreach (var (tech, name, score, marker) in found)
        {
            var warnings = new List<string>();
            if (dependencyFile is null)
                warnings.Add($"{unsupportedManager ?? "No requirements.txt or [project] section in pyproject.toml"} was found: the generated image installs from requirements.txt or a PEP 621 pyproject.toml only. " +
                             "Export one (for example 'pip freeze > requirements.txt'), or provide your own Dockerfile.");

            string? entry = null, health = null, source = null;
            var needsHealth = false;
            switch (tech)
            {
                case Tech.FastApi:
                    entry = FindObject(facts, sources, @"^(?<v>\w+)\s*(?::\s*\w+\s*)?=\s*FastAPI\(", null);
                    if (entry is null) warnings.Add("The FastAPI application object was not found (looked for 'app = FastAPI(...)'). The Dockerfile assumes main:app: change its CMD if that is wrong.");
                    health = ServerFacts.FindHealthRoute(ServerFacts.ReadAll(facts, sources)) is { } f ? f : null;
                    source = health is not null ? "found in the source" : "assumed: FastAPI's built-in /openapi.json";
                    health ??= "/openapi.json";
                    break;
                case Tech.Flask:
                    entry = FindObject(facts, sources, @"^(?<v>\w+)\s*=\s*Flask\(", null) ?? FindFactory(facts, sources);
                    if (entry is null) warnings.Add("The Flask application was not found (looked for 'app = Flask(...)' or 'def create_app'). The Dockerfile assumes app:app: change its CMD if that is wrong.");
                    health = ServerFacts.FindHealthRoute(ServerFacts.ReadAll(facts, sources));
                    if (health is null) { needsHealth = true; warnings.Add("No health route was found. Add one, for example: @app.get(\"/health\") def health(): return \"ok\". AWID never edits your code."); }
                    source = health is not null ? "found in the source" : "assumed: '/health' (you must add it)";
                    health ??= "/health";
                    break;
                default:
                    entry = FindWsgi(facts);
                    if (entry is null) warnings.Add("The project's wsgi module was not found (looked for <project>/wsgi.py). The Dockerfile assumes config.wsgi:application: change its CMD if that is wrong.");
                    health = ServerFacts.FindHealthRoute(ServerFacts.ReadAll(facts, sources.Where(s => s.EndsWith("urls.py", StringComparison.Ordinal))));
                    if (health is null) { needsHealth = true; warnings.Add("No health route was found in urls.py. Add one, for example: path(\"health\", lambda request: HttpResponse(\"ok\")). AWID never edits your code."); }
                    warnings.Add("Django needs SECRET_KEY, ALLOWED_HOSTS (your deployment's address) and DEBUG=False in production: read them from environment variables in settings.py and set them with 'awid deploy env set'. Static files need a static-file server such as WhiteNoise.");
                    source = health is not null ? "found in the source" : "assumed: '/health' (you must add it)";
                    health ??= "/health";
                    break;
            }

            yield return new DetectionCandidate(tech, name, TechFamily.Python, score, true, "", [$"{dependencyFile ?? "dependencies"}: {marker}"], new ProjectDetails
            {
                FrameworkLabel = name, DependencyFile = dependencyFile, RuntimeVersion = version, Entry = entry, HealthPath = health, HealthPathSource = source, NeedsHealthEndpoint = needsHealth, Warnings = warnings,
            });
        }
    }

    /// <summary>"module:variable" for the first file that assigns the framework's application object at the top level.</summary>
    private static string? FindObject(DirectoryFacts facts, IReadOnlyList<string> sources, string pattern, string? _)
    {
        foreach (var file in Prefer(sources))
        {
            if (facts.ReadText(file, 128 * 1024) is not { } text) continue;
            var m = Regex.Match(text, pattern, RegexOptions.Multiline);
            if (m.Success) return $"{ModuleOf(file)}:{m.Groups["v"].Value}";
        }
        return null;
    }

    private static string? FindFactory(DirectoryFacts facts, IReadOnlyList<string> sources)
    {
        foreach (var file in Prefer(sources))
            if (facts.ReadText(file, 128 * 1024) is { } text && Regex.IsMatch(text, @"^def\s+create_app\s*\(", RegexOptions.Multiline)) return $"{ModuleOf(file)}:create_app()";
        return null;
    }

    private static string? FindWsgi(DirectoryFacts facts)
    {
        foreach (var directory in facts.Directories.Order(StringComparer.Ordinal))
            if (!directory.StartsWith('.') && facts.Has($"{directory}/wsgi.py") || facts.ReadText($"{directory}/wsgi.py", 4096) is not null)
                return $"{directory}.wsgi:application";
        return facts.Has("wsgi.py") ? "wsgi:application" : null;
    }

    /// <summary>Files where an application is usually defined first, so that the answer is the conventional one.</summary>
    private static IEnumerable<string> Prefer(IReadOnlyList<string> sources)
    {
        var names = new[] { "main.py", "app.py", "app/main.py", "app/__init__.py", "src/main.py", "src/app.py", "wsgi.py", "api.py", "application.py", "server.py" };
        foreach (var n in names) if (sources.Contains(n)) yield return n;
        foreach (var s in sources.Where(s => !names.Contains(s) && !s.Contains("test", StringComparison.OrdinalIgnoreCase)).Take(40)) yield return s;
    }

    public static string ModuleOf(string file)
    {
        var path = file.EndsWith("/__init__.py", StringComparison.Ordinal) ? file[..^"/__init__.py".Length] : file[..^3];
        return path.Replace('/', '.');
    }
}

/// <summary>A Go module with one main package, found from <c>go.mod</c> and the files that declare <c>package main</c>.</summary>
public sealed class GoDetector : IProjectDetector
{
    public IEnumerable<DetectionCandidate> Detect(DirectoryFacts facts)
    {
        if (facts.ReadText("go.mod", 256 * 1024) is not { } mod) yield break;
        var version = ServerFacts.MajorMinor(Regex.Match(mod, @"^go\s+(?<v>\S+)", RegexOptions.Multiline) is { Success: true } g ? g.Groups["v"].Value : null);

        var sources = ServerFacts.Sources(facts, ".go", 200, 4).Where(f => !f.EndsWith("_test.go", StringComparison.Ordinal)).ToList();
        var mains = new SortedSet<string>(StringComparer.Ordinal);
        string allText = "";
        foreach (var file in sources)
        {
            if (facts.ReadText(file, 128 * 1024) is not { } text) continue;
            allText += text + "\n";
            if (Regex.IsMatch(text, @"^package\s+main\b", RegexOptions.Multiline) && Regex.IsMatch(text, @"^func\s+main\s*\(\s*\)", RegexOptions.Multiline))
                mains.Add(System.IO.Path.GetDirectoryName(file)?.Replace('\\', '/') is { Length: > 0 } d ? "./" + d : ".");
        }

        var warnings = new List<string>();
        if (mains.Count == 0) warnings.Add("No 'package main' with a main() function was found.");
        string? package = mains.Count == 1 ? mains.First() : mains.Contains(".") ? "." : null;
        if (mains.Count > 1 && package is null) warnings.Add($"Several main packages were found ({string.Join(", ", mains)}). The generated Dockerfile needs one: choose it with your own Dockerfile.");
        if (allText.Contains("import \"C\"", StringComparison.Ordinal) || allText.Contains("\"github.com/mattn/go-sqlite3\"", StringComparison.Ordinal))
            warnings.Add("The project uses cgo (or go-sqlite3). The generated image is built with CGO_ENABLED=0 and cannot include C code: use a pure-Go driver, or provide your own Dockerfile.");

        var health = ServerFacts.FindHealthRoute(allText);
        var hasRoot = Regex.IsMatch(allText, @"Handle(?:Func)?\(\s*""/""|\.(?:GET|Get)\(\s*""/""");
        var needsHealth = health is null && !hasRoot;
        if (needsHealth) warnings.Add("No health route was found. Add one, for example: http.HandleFunc(\"/health\", func(w http.ResponseWriter, r *http.Request) { w.Write([]byte(\"ok\")) }). AWID never edits your code.");

        var readsPort = Regex.IsMatch(allText, @"Getenv\(\s*""PORT""\s*\)|LookupEnv\(\s*""PORT""\s*\)|env:""PORT""");
        int? fixedPort = null;
        if (!readsPort && Regex.Match(allText, @"ListenAndServe(?:TLS)?\(\s*""[\w.\-]*:(?<port>\d{2,5})""") is { Success: true } m && int.TryParse(m.Groups["port"].Value, out var p) && p is > 0 and <= 65535) fixedPort = p;
        else if (!readsPort) warnings.Add("No use of the PORT variable was found. If the app listens on a fixed port, set 'port' in awid.toml to it (AWID sets PORT=8080 for apps that read it).");

        yield return new DetectionCandidate(Tech.Go, "Go application", TechFamily.Go, 70, true, "", [$"go.mod: go {version ?? "?"}", package is null ? "no single main package" : $"main package: {package}"], new ProjectDetails
        {
            FrameworkLabel = "Go application", RuntimeVersion = version, Entry = package, HealthPath = health ?? (hasRoot ? "/" : "/health"),
            HealthPathSource = health is not null ? "found in the source" : hasRoot ? "assumed: the root route" : "assumed: '/health' (you must add it)", NeedsHealthEndpoint = needsHealth,
            FixedPort = fixedPort, Warnings = warnings,
        });
    }
}

/// <summary>Spring Boot and Quarkus projects built with Maven or Gradle.</summary>
public sealed class JavaDetector : IProjectDetector
{
    public IEnumerable<DetectionCandidate> Detect(DirectoryFacts facts)
    {
        var pom = facts.ReadText("pom.xml", 2 * 1024 * 1024);
        var gradleFile = facts.Has("build.gradle.kts") ? "build.gradle.kts" : facts.Has("build.gradle") ? "build.gradle" : null;
        var gradle = gradleFile is null ? null : facts.ReadText(gradleFile, 2 * 1024 * 1024);
        var build = pom ?? gradle;
        if (build is null) yield break;

        var isGradle = pom is null;
        var lower = build.ToLowerInvariant();
        var quarkus = lower.Contains("quarkus", StringComparison.Ordinal);
        var spring = !quarkus && (lower.Contains("spring-boot", StringComparison.Ordinal) || lower.Contains("org.springframework.boot", StringComparison.Ordinal));
        if (!quarkus && !spring) yield break;

        var warnings = new List<string>();
        var wrapper = isGradle ? facts.Has("gradlew") : facts.Has("mvnw");
        var java = JavaVersion(build, isGradle);
        var sources = ServerFacts.Sources(facts, ".java", 150, 8).Concat(ServerFacts.Sources(facts, ".kt", 50, 8)).ToList();
        var text = ServerFacts.ReadAll(facts, sources.Take(80));

        string? health = null, healthSource = null;
        var needsHealth = false;
        if (spring)
        {
            if (lower.Contains("spring-boot-starter-actuator", StringComparison.Ordinal)) { health = "/actuator/health"; healthSource = "Spring Boot Actuator"; }
            else
            {
                health = ServerFacts.FindHealthRoute(text);
                if (health is not null) healthSource = "found in the source";
                else { needsHealth = true; warnings.Add("No health route was found. Add the dependency spring-boot-starter-actuator (it serves /actuator/health), or a controller for /health. AWID never edits your code."); }
            }
        }
        else
        {
            if (lower.Contains("quarkus-smallrye-health", StringComparison.Ordinal)) { health = "/q/health"; healthSource = "SmallRye Health"; }
            else
            {
                health = ServerFacts.FindHealthRoute(text);
                if (health is not null) healthSource = "found in the source";
                else { needsHealth = true; warnings.Add("No health route was found. Add the extension quarkus-smallrye-health (it serves /q/health), or a resource for /health. AWID never edits your code."); }
            }
        }

        if (!wrapper) warnings.Add($"No {(isGradle ? "gradlew" : "mvnw")} was found: the image builds with its own {(isGradle ? "Gradle" : "Maven")}, whose version may differ from yours.");
        var tech = quarkus ? Tech.Quarkus : Tech.SpringBoot;
        var label = quarkus ? "Quarkus" : "Spring Boot";
        yield return new DetectionCandidate(tech, label, TechFamily.Java, 92, true, "", [$"{(isGradle ? gradleFile : "pom.xml")}: {(quarkus ? "quarkus" : "spring-boot")}", $"{(isGradle ? "Gradle" : "Maven")}{(wrapper ? " (wrapper)" : "")}, Java {java}"], new ProjectDetails
        {
            FrameworkLabel = label, BuildTool = isGradle ? "gradle" : "maven", HasWrapper = wrapper, RuntimeVersion = java.ToString(), HealthPath = health ?? "/health", HealthPathSource = healthSource ?? "assumed: '/health' (you must add it)",
            NeedsHealthEndpoint = needsHealth, GradleKotlin = gradleFile == "build.gradle.kts", Warnings = warnings,
        });
    }

    /// <summary>The Java version the project asks for, mapped to one the base images have (8, 11, 17, 21, 25); 21 when it says nothing.</summary>
    private static int JavaVersion(string build, bool gradle)
    {
        int? requested = null;
        var patterns = gradle
            ? new[] { @"JavaLanguageVersion\.of\(\s*(\d+)", @"jvmToolchain\(\s*(\d+)", @"(?:sourceCompatibility|targetCompatibility)\s*=\s*(?:JavaVersion\.VERSION_)?['""]?(?:1[._])?(\d+)", @"languageVersion\s*=\s*JavaLanguageVersion\.of\(\s*(\d+)" }
            : new[] { @"<java\.version>\s*(?:1\.)?(\d+)", @"<maven\.compiler\.release>\s*(\d+)", @"<release>\s*(\d+)", @"<maven\.compiler\.source>\s*(?:1\.)?(\d+)" };
        foreach (var p in patterns)
            if (Regex.Match(build, p) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var v)) { requested = v; break; }
        if (requested is null) return 21;
        foreach (var supported in new[] { 8, 11, 17, 21, 25 }) if (supported >= requested) return supported;
        return 25;
    }
}

/// <summary>Laravel and Symfony projects (and the shape they share: <c>composer.json</c> and a <c>public/index.php</c>).</summary>
public sealed class PhpDetector : IProjectDetector
{
    public IEnumerable<DetectionCandidate> Detect(DirectoryFacts facts)
    {
        if (facts.ReadText("composer.json", 1024 * 1024) is not { } composer) yield break;
        var laravel = composer.Contains("laravel/framework", StringComparison.Ordinal);
        var symfony = !laravel && composer.Contains("symfony/framework-bundle", StringComparison.Ordinal);
        if (!laravel && !symfony) yield break;

        var warnings = new List<string>();
        var evidence = new List<string> { $"composer.json: {(laravel ? "laravel/framework" : "symfony/framework-bundle")}" };
        if (!facts.Has("composer.lock")) warnings.Add("No composer.lock was found: dependencies are installed as composer.json allows, which is not reproducible. Commit composer.lock.");
        if (!(facts.ReadText("public/index.php", 64 * 1024) is not null)) warnings.Add("public/index.php was not found: the web server's document root is public/.");

        var phpVersion = ServerFacts.MajorMinor(Regex.Match(composer, @"""php""\s*:\s*""(?<v>[^""]+)""") is { Success: true } m ? m.Groups["v"].Value : null) ?? "8.3";
        var extensions = Regex.Matches(composer, @"""ext-(?<e>[a-z0-9_]+)""").Select(x => x.Groups["e"].Value).Distinct().Order(StringComparer.Ordinal).ToList();

        string? health = null, source = null;
        var needsHealth = false;
        string text = ServerFacts.ReadAll(facts, new[] { "bootstrap/app.php", "routes/web.php", "routes/api.php", "config/routes.yaml" });
        foreach (var file in ServerFacts.Sources(facts, ".php", 80, 3).Where(f => f.StartsWith("src/Controller", StringComparison.Ordinal) || f.StartsWith("app/Http", StringComparison.Ordinal)))
            text += (facts.ReadText(file, 64 * 1024) ?? "") + "\n";

        if (laravel && Regex.Match(text, @"health:\s*['""](?<p>/[^'""]+)['""]") is { Success: true } hm) { health = hm.Groups["p"].Value; source = "Laravel's built-in health route"; }
        health ??= ServerFacts.FindHealthRoute(text);
        if (health is not null) source ??= "found in the source";
        else
        {
            needsHealth = true;
            warnings.Add(laravel
                ? "No health route was found. Laravel 11 and later serve /up (enable it with health: '/up' in bootstrap/app.php); otherwise add Route::get('/health', fn () => 'ok'). The home page needs APP_KEY, which is set after the first push. AWID never edits your code."
                : "No health route was found. Add a controller with #[Route('/health')] returning a Response('ok'). AWID never edits your code.");
        }

        warnings.Add(laravel
            ? "Laravel needs APP_KEY at run time (generate one with 'php artisan key:generate --show' and set it as a secret with 'awid deploy env set APP_KEY'), plus your database settings."
            : "Symfony needs APP_SECRET at run time ('awid deploy env set APP_SECRET'), plus your database settings.");
        if (facts.Has("package.json") && (facts.Has("vite.config.js") || facts.Has("vite.config.ts") || facts.Has("webpack.mix.js") || facts.Has("webpack.config.js")))
            warnings.Add("The project builds frontend assets with Node. The generated image does not run that build: commit the built assets (for example public/build), or provide your own Dockerfile.");

        var tech = laravel ? Tech.Laravel : Tech.Symfony;
        yield return new DetectionCandidate(tech, laravel ? "Laravel" : "Symfony", TechFamily.Php, 92, true, "", evidence, new ProjectDetails
        {
            FrameworkLabel = laravel ? "Laravel" : "Symfony", RuntimeVersion = phpVersion, PhpExtensions = extensions, HealthPath = health ?? "/health",
            HealthPathSource = source ?? "assumed: '/health' (you must add it)", NeedsHealthEndpoint = needsHealth, Warnings = warnings,
        });
    }
}

/// <summary>Ruby on Rails projects, from the Gemfile.</summary>
public sealed class RailsDetector : IProjectDetector
{
    public IEnumerable<DetectionCandidate> Detect(DirectoryFacts facts)
    {
        if (facts.ReadText("Gemfile", 1024 * 1024) is not { } gemfile || !Regex.IsMatch(gemfile, @"gem\s+['""]rails['""]")) yield break;

        var warnings = new List<string>();
        if (!facts.Has("Gemfile.lock")) warnings.Add("No Gemfile.lock was found: the image installs gems in deployment mode, which needs it. Run 'bundle install' and commit Gemfile.lock.");
        var version = ServerFacts.MajorMinor(facts.ReadText(".ruby-version")) ?? ServerFacts.MajorMinor(Regex.Match(gemfile, @"^\s*ruby\s+['""](?<v>[^'""]+)['""]", RegexOptions.Multiline) is { Success: true } m ? m.Groups["v"].Value : null) ?? "3.3";

        var routes = facts.ReadText("config/routes.rb", 128 * 1024) ?? "";
        string? health = null, source = null;
        var needsHealth = false;
        if (Regex.IsMatch(routes, @"rails_health_check|rails/health#show")) { health = Regex.Match(routes, @"get\s+[""'](?<p>[^""']+)[""']\s*=>\s*[""']rails/health#show[""']|get\s+[""'](?<p2>[^""']+)[""'].*rails_health_check") is { Success: true } hm ? "/" + (hm.Groups["p"].Success ? hm.Groups["p"].Value : hm.Groups["p2"].Value).TrimStart('/') : "/up"; source = "Rails' built-in health route"; }
        else if (ServerFacts.FindHealthRoute(routes) is { } found) { health = found; source = "found in config/routes.rb"; }
        else { needsHealth = true; warnings.Add("No health route was found. Rails 7.1 and later generate get \"up\" => \"rails/health#show\" in config/routes.rb: add that line, or any route that answers with a 2xx. AWID never edits your code."); }

        warnings.Add("Rails needs SECRET_KEY_BASE at run time (generate one with 'bin/rails secret' and set it as a secret with 'awid deploy env set SECRET_KEY_BASE'), plus your database settings. Database migrations are not run automatically.");
        if (facts.Has("package.json")) warnings.Add("The project has a package.json: the generated image does not install Node, so JavaScript builds (jsbundling, cssbundling) are not run. Use importmap, commit built assets, or provide your own Dockerfile.");

        yield return new DetectionCandidate(Tech.Rails, "Ruby on Rails", TechFamily.Ruby, 92, true, "", ["Gemfile: rails"], new ProjectDetails
        {
            FrameworkLabel = "Ruby on Rails", RuntimeVersion = version, HealthPath = health ?? "/up", HealthPathSource = source ?? "assumed: '/up' (you must add it)", NeedsHealthEndpoint = needsHealth, Warnings = warnings,
        });
    }
}
