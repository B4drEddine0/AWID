using System.Text;
using System.Text.RegularExpressions;

namespace Awid.Cli.Deploy.Env;

/// <summary>
/// Reads a <c>.env</c>-style file: <c>NAME=value</c> lines, optional <c>export</c>, <c>#</c> comments, double-quoted values (escapes <c>\n</c> <c>\r</c> <c>\t</c> <c>\"</c> <c>\\</c>) and
/// single-quoted values (literal). No variable substitution and no multi-line values: what is in the file is what is sent. Problems are reported with the LINE NUMBER only, never with the
/// text of the line, because a line holds a secret.
/// </summary>
public static partial class DotEnvFile
{
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,254}\z")]
    private static partial Regex NamePattern();

    public sealed record Result(IReadOnlyDictionary<string, string> Values, IReadOnlyList<string> Problems);

    public static Result Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var firstLine = new Dictionary<string, int>(StringComparer.Ordinal);
        var problems = new List<string>();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (lines.Length > 0 && lines[0].Length > 0 && lines[0][0] == '﻿') lines[0] = lines[0][1..];

        for (var i = 0; i < lines.Length; i++)
        {
            var number = i + 1;
            var line = lines[i].Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line.StartsWith("export ", StringComparison.Ordinal) || line.StartsWith("export\t", StringComparison.Ordinal)) line = line[7..].TrimStart();

            var eq = line.IndexOf('=');
            if (eq <= 0) { problems.Add($"line {number}: expected NAME=value."); continue; }
            var name = line[..eq].TrimEnd();
            if (!NamePattern().IsMatch(name)) { problems.Add($"line {number}: the name is not valid (letters, digits and '_', not starting with a digit)."); continue; }

            var rest = line[(eq + 1)..].TrimStart();
            if (!TryReadValue(rest, out var value, out var problem)) { problems.Add($"line {number}: {problem}"); continue; }

            if (values.ContainsKey(name)) { problems.Add($"line {number}: '{name}' is already set on line {firstLine[name]}."); continue; }
            values[name] = value;
            firstLine[name] = number;
        }

        return new Result(values, problems);
    }

    private static bool TryReadValue(string rest, out string value, out string problem)
    {
        value = ""; problem = "";
        if (rest.Length == 0) return true;

        if (rest[0] == '"')
        {
            var sb = new StringBuilder();
            for (var i = 1; i < rest.Length; i++)
            {
                var c = rest[i];
                if (c == '\\' && i + 1 < rest.Length)
                {
                    i++;
                    sb.Append(rest[i] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', '"' => '"', '\\' => '\\', var other => other });
                    continue;
                }
                if (c == '"')
                {
                    var tail = rest[(i + 1)..].Trim();
                    if (tail.Length > 0 && tail[0] != '#') { problem = "unexpected text after the closing quote."; return false; }
                    value = sb.ToString();
                    return true;
                }
                sb.Append(c);
            }
            problem = "the quote is not closed (multi-line values are not supported).";
            return false;
        }

        if (rest[0] == '\'')
        {
            var close = rest.IndexOf('\'', 1);
            if (close < 0) { problem = "the quote is not closed (multi-line values are not supported)."; return false; }
            var tail = rest[(close + 1)..].Trim();
            if (tail.Length > 0 && tail[0] != '#') { problem = "unexpected text after the closing quote."; return false; }
            value = rest[1..close];
            return true;
        }

        // Unquoted: up to a ' #' comment, trimmed.
        var hash = -1;
        for (var i = 0; i < rest.Length; i++)
            if (rest[i] == '#' && i > 0 && char.IsWhiteSpace(rest[i - 1])) { hash = i; break; }
        value = (hash >= 0 ? rest[..hash] : rest).TrimEnd();
        return true;
    }
}
