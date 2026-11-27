using System.Text.RegularExpressions;

namespace Awid.Cli.Deploy.Init;

/// <summary>
/// The <c>.dockerignore</c> rules of the Docker build context (the semantics of BuildKit: patterns are relative to the context root, evaluated in order, the LAST match wins,
/// <c>!</c> re-includes, <c>*</c> and <c>?</c> do not cross a '/', <c>**</c> does, and a pattern that matches a directory excludes everything under it).
/// Used to generate a safe default file, to warn about secrets that would be sent to the build, and by the push pre-flight.
/// </summary>
public sealed class DockerIgnore
{
    private sealed record Rule(Regex Pattern, bool Negated);

    private readonly List<Rule> _rules;

    private DockerIgnore(List<Rule> rules) => _rules = rules;

    public static DockerIgnore Empty { get; } = new([]);

    public static DockerIgnore Parse(string? text)
    {
        var rules = new List<Rule>();
        foreach (var raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var negated = false;
            if (line.StartsWith('!')) { negated = true; line = line[1..].Trim(); }
            line = line.Replace('\\', '/').TrimStart('/');
            while (line.StartsWith("./", StringComparison.Ordinal)) line = line[2..];
            line = line.TrimEnd('/');
            if (line.Length == 0) continue;

            rules.Add(new Rule(ToRegex(line), negated));
        }
        return new DockerIgnore(rules);
    }

    /// <summary>Whether the file or directory at <paramref name="relativePath"/> (forward slashes, relative to the context root) is left out of the build context.</summary>
    public bool IsIgnored(string relativePath)
    {
        var path = relativePath.Replace('\\', '/').Trim('/');
        if (path.Length == 0) return false;

        var ignored = false;
        foreach (var rule in _rules)
        {
            if (MatchesPathOrParent(rule.Pattern, path)) ignored = !rule.Negated;
        }
        return ignored;
    }

    private static bool MatchesPathOrParent(Regex pattern, string path)
    {
        // The path itself, then each parent directory: a pattern that matches a directory excludes all of its contents.
        if (pattern.IsMatch(path)) return true;
        for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
        {
            if (pattern.IsMatch(path[..slash])) return true;
        }
        return false;
    }

    private static Regex ToRegex(string pattern)
    {
        var sb = new System.Text.StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            switch (c)
            {
                case '*' when i + 1 < pattern.Length && pattern[i + 1] == '*':
                    // "**/" matches zero or more directories; a trailing "**" matches everything below.
                    if (i + 2 < pattern.Length && pattern[i + 2] == '/') { sb.Append("(?:.*/)?"); i += 2; }
                    else { sb.Append(".*"); i++; }
                    break;
                case '*': sb.Append("[^/]*"); break;
                case '?': sb.Append("[^/]"); break;
                case '[':
                    var close = pattern.IndexOf(']', i + 1);
                    if (close < 0) { sb.Append("\\["); break; }
                    var set = pattern[(i + 1)..close];
                    if (set.StartsWith('!')) set = "^" + set[1..];
                    sb.Append('[').Append(set.Replace("\\", "\\\\")).Append(']');
                    i = close;
                    break;
                default: sb.Append(Regex.Escape(c.ToString())); break;
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant);
    }

    // ---- what a developer's project usually must keep out of the image ---------------------------------------------------------------------------------

    /// <summary>File names and patterns that very often hold a credential. A file matching one of them that the build context would still contain is reported.</summary>
    private static readonly Regex SecretFileName = new(
        @"^(\.env(\..*)?|.*\.(pem|key|p12|pfx|jks|keystore|kdbx)|id_(rsa|dsa|ecdsa|ed25519)(\.pub)?|\.npmrc|\.pypirc|\.netrc|\.git-credentials|\.htpasswd|credentials(\.json)?|secrets?(\.json|\.ya?ml)?|service-account.*\.json|.*-credentials\.json|appsettings\.(Development|Local|Production)\.json|\.aws|\.docker)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The <c>.env</c> templates that are meant to be committed and carry no values.</summary>
    private static readonly Regex SafeEnvTemplate = new(@"^\.env\.(example|sample|template|dist)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> NeverDescend = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", ".next", "bin", "obj", "vendor", "target", ".venv", "venv", "__pycache__" };

    /// <summary>
    /// Files under <paramref name="contextDirectory"/> that look like credentials and that this ignore file would NOT keep out of the build context (relative paths, at most
    /// <paramref name="limit"/>). A bounded walk: it never descends into ignored directories or the usual dependency folders.
    /// </summary>
    public IReadOnlyList<string> SecretFilesInContext(string contextDirectory, int limit = 20)
    {
        var found = new List<string>();
        var visited = 0;

        void Walk(string directory, string relative)
        {
            if (found.Count >= limit || visited > 50_000) return;
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(directory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

            foreach (var entry in entries)
            {
                visited++;
                var name = Path.GetFileName(entry);
                var rel = relative.Length == 0 ? name : relative + "/" + name;
                var isDirectory = Directory.Exists(entry);
                if (isDirectory)
                {
                    if (NeverDescend.Contains(name) || IsIgnored(rel)) continue;
                    if (SecretFileName.IsMatch(name) && !SafeEnvTemplate.IsMatch(name)) { found.Add(rel + "/"); continue; }   // e.g. a .aws or .docker folder
                    Walk(entry, rel);
                }
                else if (SecretFileName.IsMatch(name) && !SafeEnvTemplate.IsMatch(name) && !IsIgnored(rel))
                {
                    found.Add(rel);
                }
                if (found.Count >= limit) return;
            }
        }

        Walk(contextDirectory, "");
        return found;
    }

    /// <summary>The ignore file that applies to <paramref name="dockerfileName"/>: <c>&lt;dockerfile&gt;.dockerignore</c> wins over <c>.dockerignore</c> (BuildKit's rule).</summary>
    public static string? FindFor(string contextDirectory, string dockerfileName)
    {
        var specific = Path.Combine(contextDirectory, dockerfileName + ".dockerignore");
        if (File.Exists(specific)) return specific;
        var general = Path.Combine(contextDirectory, ".dockerignore");
        return File.Exists(general) ? general : null;
    }

    public static DockerIgnore Load(string contextDirectory, string dockerfileName)
    {
        var path = FindFor(contextDirectory, dockerfileName);
        return path is null ? Empty : Parse(File.ReadAllText(path));
    }
}
