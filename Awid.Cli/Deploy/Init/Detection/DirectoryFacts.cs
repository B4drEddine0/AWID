using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Awid.Cli.Deploy.Init.Detection;

/// <summary>The fields of a <c>package.json</c> that detection and the templates use.</summary>
public sealed record PackageJsonFacts(
    string? Name,
    IReadOnlyDictionary<string, string> Scripts,
    IReadOnlySet<string> Dependencies,
    bool HasWorkspaces,
    string? PackageManagerField,
    string? EnginesNode,
    string? Type,
    string? Main)
{
    public bool Has(string dependency) => Dependencies.Contains(dependency);
    public bool HasAny(params string[] dependencies) => dependencies.Any(Dependencies.Contains);
    public string? Script(string name) => Scripts.TryGetValue(name, out var s) ? s : null;
}

/// <summary>The fields of a <c>.csproj</c> that detection and the templates use.</summary>
public sealed record CsprojFacts(
    string RelativePath,
    string FullPath,
    string? Sdk,
    IReadOnlyList<string> TargetFrameworks,
    string? OutputType,
    string? AssemblyName,
    IReadOnlySet<string> PackageReferences,
    IReadOnlyList<string> ProjectReferences)
{
    public string RelativeDirectory => Path.GetDirectoryName(RelativePath)?.Replace('\\', '/') ?? "";
}

/// <summary>What a Dockerfile the developer already has says about itself.</summary>
public sealed record DockerfileFacts(IReadOnlyList<int> ExposedPorts, bool DeclaresVolume, bool SetsUser, IReadOnlyList<string> FromImages)
{
    private static readonly Regex Expose = new(@"^\s*EXPOSE\s+(?<ports>.+)$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
    private static readonly Regex Volume = new(@"^\s*VOLUME\b", RegexOptions.IgnoreCase | RegexOptions.Multiline);
    private static readonly Regex User = new(@"^\s*USER\s+(?!root\b|0\b)\S+", RegexOptions.IgnoreCase | RegexOptions.Multiline);
    private static readonly Regex From = new(@"^\s*FROM\s+(?:--\S+\s+)*(?<image>\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);

    public static DockerfileFacts Parse(string text)
    {
        var ports = new List<int>();
        foreach (Match m in Expose.Matches(text))
            foreach (var token in m.Groups["ports"].Value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            {
                var number = token.Split('/')[0];
                if (int.TryParse(number, out var port) && port is > 0 and <= 65535) ports.Add(port);
            }

        return new DockerfileFacts(ports.Distinct().ToList(), Volume.IsMatch(text), User.IsMatch(text),
            From.Matches(text).Select(m => m.Groups["image"].Value).ToList());
    }
}

/// <summary>
/// What one folder looks like: its top-level files and folders, and the parsed manifests. Reading only: nothing is executed, nothing is downloaded, and a manifest that cannot
/// be parsed is a note, never a crash (a project file is untrusted input).
/// </summary>
public sealed class DirectoryFacts
{
    /// <summary>Folders that hold dependencies, build output or tooling state, never the developer's project: never scanned.</summary>
    public static readonly IReadOnlySet<string> IgnoredDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".hg", ".svn", "bin", "obj", "dist", "build", "out", ".next", ".nuxt", ".output", ".svelte-kit", ".angular", ".turbo", ".cache", ".idea", ".vs", ".vscode",
        "vendor", "target", ".gradle", "__pycache__", ".venv", "venv", "env", ".tox", ".mypy_cache", ".pytest_cache", "coverage", "tmp", "temp", ".terraform", "packages-cache",
    };

    private const long MaxManifestBytes = 2 * 1024 * 1024;

    public string Path { get; }
    public IReadOnlySet<string> Files { get; }
    public IReadOnlySet<string> Directories { get; }
    public PackageJsonFacts? Package { get; private set; }
    public string? PackageError { get; private set; }
    public IReadOnlyList<CsprojFacts> Csprojs { get; private set; } = [];
    public IReadOnlyList<string> Notes { get; private set; } = [];

    private DirectoryFacts(string path, IReadOnlySet<string> files, IReadOnlySet<string> directories)
    {
        Path = path;
        Files = files;
        Directories = directories;
    }

    public bool Has(string file) => Files.Contains(file);
    public bool HasAny(params string[] files) => files.Any(Files.Contains);
    public bool HasDirectory(string name) => Directories.Contains(name);

    /// <summary>The name of the Dockerfile the developer already has (<c>Dockerfile</c> or <c>Containerfile</c>), or null.</summary>
    public string? ExistingDockerfile => Files.FirstOrDefault(f => f.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase)) ??
                                         Files.FirstOrDefault(f => f.Equals("Containerfile", StringComparison.OrdinalIgnoreCase));

    public static DirectoryFacts Load(string directory, string? scanRoot = null)
    {
        var full = System.IO.Path.GetFullPath(directory);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(full))
            {
                var name = System.IO.Path.GetFileName(entry);
                if (Directory.Exists(entry)) directories.Add(name); else files.Add(name);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* an unreadable folder has no facts */ }

        var facts = new DirectoryFacts(full, files, directories);
        var notes = new List<string>();
        facts.LoadPackageJson();
        facts.LoadCsprojs(scanRoot ?? full, notes);
        facts.Notes = notes;
        return facts;
    }

    // ---- package.json --------------------------------------------------------------------------------------------------------------------------

    private void LoadPackageJson()
    {
        if (!Has("package.json")) return;
        var text = ReadText("package.json", MaxManifestBytes);
        if (text is null) return;

        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { PackageError = "package.json is not a JSON object"; return; }

            string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty("scripts", out var s) && s.ValueKind == JsonValueKind.Object)
                foreach (var p in s.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String) scripts[p.Name] = p.Value.GetString()!;

            var dependencies = new HashSet<string>(StringComparer.Ordinal);
            foreach (var section in new[] { "dependencies", "devDependencies", "optionalDependencies", "peerDependencies" })
                if (root.TryGetProperty(section, out var d) && d.ValueKind == JsonValueKind.Object)
                    foreach (var p in d.EnumerateObject()) dependencies.Add(p.Name);

            string? engines = null;
            if (root.TryGetProperty("engines", out var e) && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("node", out var n) && n.ValueKind == JsonValueKind.String)
                engines = n.GetString();

            var hasWorkspaces = root.TryGetProperty("workspaces", out var w) && w.ValueKind is JsonValueKind.Array or JsonValueKind.Object;
            Package = new PackageJsonFacts(Str("name"), scripts, dependencies, hasWorkspaces, Str("packageManager"), engines, Str("type"), Str("main"));
        }
        catch (JsonException ex)
        {
            PackageError = $"package.json could not be read ({ex.Message.Split('.')[0]})";
        }
    }

    // ---- .csproj and .sln ----------------------------------------------------------------------------------------------------------------------

    private static readonly Regex SolutionProject = new("^Project\\(\"[^\"]+\"\\)\\s*=\\s*\"[^\"]*\",\\s*\"(?<path>[^\"]+\\.csproj)\"", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private void LoadCsprojs(string scanRoot, List<string> notes)
    {
        var paths = new List<string>();
        paths.AddRange(Files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).Select(f => System.IO.Path.Combine(Path, f)));

        // A solution names its projects: the web project is often not in the folder where the .sln is.
        foreach (var sln in Files.Where(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)))
        {
            var text = ReadText(sln, MaxManifestBytes);
            if (text is null) continue;
            foreach (Match m in SolutionProject.Matches(text))
            {
                var combined = System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, m.Groups["path"].Value.Replace('\\', System.IO.Path.DirectorySeparatorChar)));
                if (IsInside(combined, Path)) paths.Add(combined);
            }
        }
        foreach (var slnx in Files.Where(f => f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)))
        {
            var text = ReadText(slnx, MaxManifestBytes);
            if (text is null) continue;
            foreach (Match m in Regex.Matches(text, "<Project\\s+Path=\"(?<path>[^\"]+\\.csproj)\"", RegexOptions.IgnoreCase))
            {
                var combined = System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, m.Groups["path"].Value.Replace('\\', System.IO.Path.DirectorySeparatorChar)));
                if (IsInside(combined, Path)) paths.Add(combined);
            }
        }

        var parsed = new List<CsprojFacts>();
        foreach (var full in paths.Distinct(StringComparer.OrdinalIgnoreCase).Take(60))
        {
            if (!File.Exists(full)) continue;
            var facts = ParseCsproj(full, Path, notes);
            if (facts is not null) parsed.Add(facts);
        }
        Csprojs = parsed;
    }

    private static bool IsInside(string candidate, string root) =>
        candidate.StartsWith(System.IO.Path.GetFullPath(root).TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static CsprojFacts? ParseCsproj(string fullPath, string relativeTo, List<string>? notes = null)
    {
        try
        {
            if (new FileInfo(fullPath).Length > MaxManifestBytes) return null;
            // DTDs prohibited and no resolver: a project file is untrusted input (XML external entities).
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(fullPath, settings);
            var doc = XDocument.Load(reader);
            var root = doc.Root;
            if (root is null) return null;

            string? Prop(string name) => root.Descendants().Where(e => e.Name.LocalName == name).Select(e => e.Value.Trim()).FirstOrDefault(v => v.Length > 0);

            var frameworks = new List<string>();
            foreach (var value in new[] { Prop("TargetFramework"), Prop("TargetFrameworks") })
                if (value is not null) frameworks.AddRange(value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

            var packageReferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in root.Descendants().Where(e => e.Name.LocalName == "PackageReference"))
                if ((string?)e.Attribute("Include") is { Length: > 0 } include) packageReferences.Add(include);

            var projectReferences = new List<string>();
            var directory = System.IO.Path.GetDirectoryName(fullPath)!;
            foreach (var e in root.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
                if ((string?)e.Attribute("Include") is { Length: > 0 } include)
                    projectReferences.Add(System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, include.Replace('\\', System.IO.Path.DirectorySeparatorChar))));

            var relative = System.IO.Path.GetRelativePath(relativeTo, fullPath).Replace('\\', '/');
            return new CsprojFacts(relative, fullPath, (string?)root.Attribute("Sdk"), frameworks, Prop("OutputType"), Prop("AssemblyName"), packageReferences, projectReferences);
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            notes?.Add($"{System.IO.Path.GetFileName(fullPath)} could not be read ({ex.GetType().Name})");
            return null;
        }
    }

    // ---- small helpers for detectors -------------------------------------------------------------------------------------------------------------

    /// <summary>The text of a file in this folder (<paramref name="relative"/> may include sub-folders), or null if it is missing, too large or unreadable.</summary>
    public string? ReadText(string relative, long maxBytes = 256 * 1024)
    {
        try
        {
            var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, relative));
            if (!IsInside(full, Path) || !File.Exists(full) || new FileInfo(full).Length > maxBytes) return null;
            return File.ReadAllText(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Source files under this folder with one of <paramref name="extensions"/>, a bounded walk that skips dependency and build folders. For small, targeted questions only
    /// ("is there a /health route?"); never a code analysis.
    /// </summary>
    public IEnumerable<string> SourceFiles(string[] extensions, int maxFiles = 300, int maxDepth = 5, params string[] underFolders)
    {
        var count = 0;
        var roots = underFolders.Length == 0 ? [Path] : underFolders.Select(f => System.IO.Path.Combine(Path, f)).Where(Directory.Exists).ToArray();
        foreach (var root in roots)
        {
            var stack = new Stack<(string Dir, int Depth)>();
            stack.Push((root, 0));
            while (stack.Count > 0 && count < maxFiles)
            {
                var (dir, depth) = stack.Pop();
                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(dir).ToList(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

                foreach (var entry in entries)
                {
                    var name = System.IO.Path.GetFileName(entry);
                    if (Directory.Exists(entry))
                    {
                        if (depth < maxDepth && !IgnoredDirectories.Contains(name) && !name.StartsWith('.')) stack.Push((entry, depth + 1));
                    }
                    else if (extensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (++count > maxFiles) yield break;
                        yield return entry;
                    }
                }
            }
        }
    }

    /// <summary>Reads at most <paramref name="maxBytes"/> of a file found by <see cref="SourceFiles"/>.</summary>
    public static string? ReadFile(string fullPath, long maxBytes = 256 * 1024)
    {
        try { return new FileInfo(fullPath).Length > maxBytes ? null : File.ReadAllText(fullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
