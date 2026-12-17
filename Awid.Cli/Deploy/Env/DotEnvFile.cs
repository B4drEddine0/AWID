using System.Text;
using System.Text.RegularExpressions;

namespace Awid.Cli.Deploy.Env;

/// <summary>
/// Reads a <c>.env</c> file the way the common loaders do, so that a variable has the value here that it has on the developer's machine: <c>NAME=value</c> lines, optional <c>export</c>,
/// <c>#</c> comments (a '#' in an unquoted value is a comment only after a space), and values in double quotes (escapes <c>\n</c> <c>\r</c> <c>\t</c> <c>\"</c> <c>\\</c> <c>\$</c>; any other
/// backslash stays), single quotes or backticks (both literal). A quoted value may span lines. Nothing is substituted: <c>${OTHER}</c> is kept as it is, and reported.
///
/// The dashboard reads pasted files with the same rules (<c>dashboard/src/dotenv.ts</c>); both are pinned to <c>dashboard/src/dotenv-cases.json</c>. Problems name the LINE, never its text,
/// because a line holds a secret.
/// </summary>
public static partial class DotEnvFile
{
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,254}\z")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"\$(\{[A-Za-z_]|[A-Za-z_])")]
    private static partial Regex Reference();

    /// <param name="References">Names whose value refers to another variable (<c>${OTHER}</c>), which an app receives as it is written.</param>
    public sealed record Result(IReadOnlyDictionary<string, string> Values, IReadOnlyList<string> Problems, IReadOnlyList<string> References);

    public static Result Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var firstLine = new Dictionary<string, int>(StringComparer.Ordinal);
        var problems = new List<string>();
        var references = new List<string>();
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('﻿');

        var number = 0;
        for (var at = 0; at < text.Length;)
        {
            number++;
            var start = at;
            var end = EndOfLine(text, at);
            var line = text[start..end];
            at = end + 1;

            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#') continue;

            var eq = line.IndexOf('=');
            var name = eq < 0 ? "" : line[..eq].Trim();
            if (name.StartsWith("export ", StringComparison.Ordinal) || name.StartsWith("export\t", StringComparison.Ordinal)) name = name[7..].TrimStart();
            if (name.Length == 0) { problems.Add($"line {number}: expected NAME=value."); continue; }
            if (!NamePattern().IsMatch(name))
            {
                problems.Add($"line {number}: the name is not valid (letters, digits and '_', not starting with a digit)."
                    + (name.Contains(':') ? " Write '__' instead of ':' (ASP.NET Core reads it the same)." : name.Contains('.') ? " Write '_' instead of '.', in capitals (Spring Boot reads it the same)." : ""));
                continue;
            }

            var first = number;
            var rest = line[(eq + 1)..];
            var open = eq + 1 + rest.Length - rest.TrimStart().Length;
            var quote = open < line.Length && line[open] is '"' or '\'' or '`' ? line[open] : '\0';
            string value;
            if (quote != '\0')
            {
                var (read, after) = Quoted(text, start + open);
                if (read is null) { problems.Add($"line {number}: the quote is not closed."); continue; }
                end = EndOfLine(text, after);
                number += text.AsSpan(start, end - start).Count('\n');
                at = end + 1;
                var tail = text[after..end].Trim();
                if (tail.Length > 0 && tail[0] != '#') { problems.Add($"line {first}: unexpected text after the closing quote."); continue; }
                value = read;
            }
            else
            {
                var hash = -1;
                for (var i = 1; i < rest.Length && hash < 0; i++)
                    if (rest[i] == '#' && char.IsWhiteSpace(rest[i - 1])) hash = i;
                value = (hash >= 0 ? rest[..hash] : rest).Trim();
            }

            if (!values.TryAdd(name, value)) { problems.Add($"line {first}: '{name}' is already set on line {firstLine[name]}."); continue; }
            firstLine[name] = first;
            if (quote is '\0' or '"' && Reference().IsMatch(value)) references.Add(name);
        }

        return new Result(values, problems, references);
    }

    private static int EndOfLine(string text, int from) => text.IndexOf('\n', from) is >= 0 and var i ? i : text.Length;

    /// <summary>The value of the quoted text that starts at <paramref name="open"/>, and where it ends; null when the quote is never closed.</summary>
    private static (string? Value, int After) Quoted(string text, int open)
    {
        var quote = text[open];
        if (quote != '"')
        {
            var close = text.IndexOf(quote, open + 1);
            return close < 0 ? (null, 0) : (text[(open + 1)..close], close + 1);
        }

        var sb = new StringBuilder();
        for (var i = open + 1; i < text.Length; i++)
        {
            if (text[i] == '"') return (sb.ToString(), i + 1);
            if (text[i] != '\\' || i + 1 == text.Length) { sb.Append(text[i]); continue; }
            var next = text[++i];
            _ = next switch { 'n' => sb.Append('\n'), 'r' => sb.Append('\r'), 't' => sb.Append('\t'), '"' or '\\' or '$' => sb.Append(next), _ => sb.Append('\\').Append(next) };
        }
        return (null, 0);
    }
}
