namespace Awid.Cli.Deploy;

/// <summary>
/// Minimal parser and writer for <c>awid.toml</c> project files.
/// Supports a fixed schema: top-level string/int/float keys and an <c>[env]</c> section of string values.
/// </summary>
public sealed class AwidToml
{
    public const string FileName = "awid.toml";

    // ---- Fields -----------------------------------------------------------------------

    /// <summary>Deployment name (3-63 lowercase alphanumeric and hyphens). Required for push/create.</summary>
    public string? Name { get; set; }

    /// <summary>
    /// Image repository without tag or digest: <c>&lt;registry&gt;.azurecr.io/&lt;your-user-id&gt;/my-app</c> (the platform registry, your own user ID as the namespace).
    /// <c>push</c> appends the digest after building/pushing.
    /// </summary>
    public string? Image { get; set; }

    /// <summary>Port the container listens on (default 8080).</summary>
    public int Port { get; set; } = 8080;

    /// <summary>Memory limit in MB (default 256).</summary>
    public int MemoryMb { get; set; } = 256;

    /// <summary>CPU limit in cores (default 0.25).</summary>
    public double CpuCores { get; set; } = 0.25;

    /// <summary>Disk limit in MB (default 512).</summary>
    public int DiskMb { get; set; } = 512;

    /// <summary>HTTP health-check path (default /health).</summary>
    public string HealthCheckPath { get; set; } = "/health";

    /// <summary>Environment variables from the <c>[env]</c> section.</summary>
    public Dictionary<string, string> Env { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// True when the file has an <c>[env]</c> section (even an empty one). It decides whether <c>awid deploy push</c> sends environment variables at all: a file without one leaves
    /// the deployment's variables alone, a file with one (the variables listed, or none) states the deployment's complete set.
    /// </summary>
    public bool HasEnvSection { get; private set; }

    // ---- I/O --------------------------------------------------------------------------

    /// <summary>
    /// Tries to load <c>awid.toml</c> from <paramref name="directory"/>.
    /// Returns <c>null</c> if the file does not exist.
    /// Throws <see cref="FormatException"/> for parse errors.
    /// </summary>
    public static AwidToml? TryLoad(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
            return null;

        return Parse(File.ReadAllLines(path), path);
    }

    /// <summary>
    /// Writes an <c>awid.toml</c> file into <paramref name="directory"/>.
    /// Does NOT overwrite an existing file — callers must check first.
    /// </summary>
    public void Save(string directory)
    {
        var path = Path.Combine(directory, FileName);
        File.WriteAllText(path, Serialize());
    }

    // ---- Template ---------------------------------------------------------------------

    /// <summary>Returns a starter template with the given name and image, with all defaults commented in.</summary>
    public static string Template(string name, string image) => $"""
        # awid.toml — AWID Deploy project configuration
        # Run 'awid deploy push' to build, push, and deploy. The first push creates the deployment named
        # below; later pushes update that same deployment (same id and URL). The name cannot be changed.
        # Run 'awid deploy --help' for all subcommands.

        name   = "{name}"
        image  = "{image}"
        port   = 8080
        memory = 256
        cpu    = 0.25
        # disk = 512
        # health_check_path = "/health"

        # Environment variables. Without an [env] section a push leaves the deployment's variables as they are.
        # With one, it is the COMPLETE set: a push replaces all of them, and an empty [env] removes them all.
        # [env]
        # DATABASE_URL = "postgres://..."
        """;

    // ---- Serialisation ----------------------------------------------------------------

    private string Serialize()
    {
        var lines = new List<string>
        {
            "# awid.toml — AWID Deploy project configuration",
            "",
        };

        void AddStr(string key, string? value) { if (value is not null) lines.Add($"{key} = \"{Escape(value)}\""); }
        void AddInt(string key, int value) => lines.Add($"{key} = {value}");
        void AddFloat(string key, double value) => lines.Add($"{key} = {value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");

        AddStr("name", Name);
        AddStr("image", Image);
        AddInt("port", Port);
        AddInt("memory", MemoryMb);
        AddFloat("cpu", CpuCores);
        AddInt("disk", DiskMb);
        AddStr("health_check_path", HealthCheckPath);

        if (Env.Count > 0)
        {
            lines.Add("");
            lines.Add("[env]");
            foreach (var kv in Env)
                lines.Add($"{kv.Key} = \"{Escape(kv.Value)}\"");
        }

        lines.Add("");
        return string.Join('\n', lines);
    }

    // ---- Parser -----------------------------------------------------------------------

    private static AwidToml Parse(string[] lines, string sourcePath)
    {
        var result = new AwidToml();
        var section = "";

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var line = StripComment(raw).Trim();

            if (line.Length == 0)
                continue;

            // Section header
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                if (section == "env") result.HasEnvSection = true;
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
                throw new FormatException($"{sourcePath}:{i + 1}: expected key = value, got: {raw}");

            var key = line[..eq].Trim();
            var valueToken = line[(eq + 1)..].Trim();

            if (section == "env")
            {
                result.Env[key] = ParseString(valueToken, sourcePath, i + 1);
                continue;
            }

            switch (key)
            {
                case "name":
                    result.Name = ParseString(valueToken, sourcePath, i + 1);
                    break;
                case "image":
                    result.Image = ParseString(valueToken, sourcePath, i + 1);
                    break;
                case "port":
                    result.Port = ParseInt(valueToken, sourcePath, i + 1);
                    break;
                case "memory":
                    result.MemoryMb = ParseInt(valueToken, sourcePath, i + 1);
                    break;
                case "cpu":
                    result.CpuCores = ParseFloat(valueToken, sourcePath, i + 1);
                    break;
                case "disk":
                    result.DiskMb = ParseInt(valueToken, sourcePath, i + 1);
                    break;
                case "health_check_path":
                    result.HealthCheckPath = ParseString(valueToken, sourcePath, i + 1);
                    break;
                default:
                    // Silently ignore unknown top-level keys for forward compatibility.
                    break;
            }
        }

        return result;
    }

    private static string StripComment(string line)
    {
        // A '#' outside a quoted string starts a comment.
        var inString = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"' && (i == 0 || line[i - 1] != '\\'))
                inString = !inString;
            else if (line[i] == '#' && !inString)
                return line[..i];
        }

        return line;
    }

    private static string ParseString(string token, string path, int line)
    {
        if (token.StartsWith('"') && token.EndsWith('"') && token.Length >= 2)
        {
            return UnescapeString(token[1..^1], path, line);
        }

        throw new FormatException($"{path}:{line}: expected a quoted string, got: {token}");
    }

    private static string UnescapeString(string inner, string path, int line)
    {
        var sb = new System.Text.StringBuilder(inner.Length);
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] != '\\')
            {
                sb.Append(inner[i]);
                continue;
            }

            if (i + 1 >= inner.Length)
                throw new FormatException($"{path}:{line}: unterminated escape sequence at end of string");

            i++;
            switch (inner[i])
            {
                case '\\': sb.Append('\\'); break;
                case '"':  sb.Append('"');  break;
                case 'n':  sb.Append('\n'); break;
                case 't':  sb.Append('\t'); break;
                default:
                    throw new FormatException($"{path}:{line}: unknown escape sequence '\\{inner[i]}'");
            }
        }

        return sb.ToString();
    }

    private static int ParseInt(string token, string path, int line)
    {
        if (int.TryParse(token, out var v))
            return v;
        throw new FormatException($"{path}:{line}: expected an integer, got: {token}");
    }

    private static double ParseFloat(string token, string path, int line)
    {
        if (double.TryParse(token, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v))
            return v;
        throw new FormatException($"{path}:{line}: expected a number, got: {token}");
    }

    private static string Escape(string s) =>
        // Order matters: backslash must be doubled before inserting any new backslash sequences.
        s.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\t", "\\t").Replace("\"", "\\\"");
}
