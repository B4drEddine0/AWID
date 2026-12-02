using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Awid.Runtime;

/// <summary>
/// The ONE normalisation and validation of a customer's own host name (custom domain), used by the Deploy API (what a user may claim) and by the Runtime Manager
/// (what may be written into a Caddy route), so the two can never disagree. A valid result is the ASCII (punycode), lower-case form without a trailing dot:
/// <c>"Shop.Example.COM."</c> -> <c>shop.example.com</c>, <c>"bücher.example"</c> -> <c>xn--bcher-kva.example</c>.
/// Refused: schemes, paths, queries, ports, user info, wildcards, IP addresses, single labels, reserved and special-use names (RFC 6761/6762/7686), and every name
/// under AWID's own domains (a deployment already has <c>https://&lt;name&gt;.&lt;public domain&gt;</c>; letting a tenant claim an AWID name would let it shadow AWID).
/// </summary>
public static partial class CustomHostname
{
    public const int MaxLength = 253;

    private static readonly IdnMapping Idn = new() { AllowUnassigned = false, UseStd3AsciiRules = true };

    /// <summary>Top-level names that never denote a public domain.</summary>
    private static readonly HashSet<string> SpecialUseTlds = new(StringComparer.Ordinal) { "localhost", "local", "test", "invalid", "example", "onion", "internal", "arpa", "lan", "home", "corp", "localdomain" };

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex LabelPattern();

    /// <summary>The normalised host name, or why <paramref name="input"/> is refused (a sentence a user can act on). Exactly one of the two is non-null.</summary>
    public static (string? Hostname, string? Problem) Normalize(string? input, IEnumerable<string> reservedSuffixes)
    {
        var raw = input?.Trim();
        if (string.IsNullOrEmpty(raw)) return (null, "Enter a domain name, for example app.example.com.");
        if (raw.Length > 300) return (null, "This domain name is too long.");
        if (raw.Contains("://", StringComparison.Ordinal) || raw.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
            return (null, "Enter only the domain name, without http:// or https://.");
        if (raw.IndexOfAny(['/', '?', '#', '\\']) >= 0) return (null, "Enter only the domain name, without a path or query.");
        if (raw.Contains('@')) return (null, "Enter only the domain name, without a user name.");
        if (raw.StartsWith('[') || IPAddress.TryParse(raw, out _)) return (null, "IP addresses cannot be used; enter a domain name such as app.example.com.");
        if (raw.Contains(':')) return (null, "Enter the domain name without a port; HTTPS on port 443 is used.");
        if (raw.Contains('*')) return (null, "Wildcard domains are not supported; add each host name separately.");
        if (raw.Any(char.IsWhiteSpace)) return (null, "A domain name cannot contain spaces.");

        var name = raw.EndsWith('.') ? raw[..^1] : raw;
        string ascii;
        try { ascii = Idn.GetAscii(name).ToLowerInvariant(); }
        catch (ArgumentException) { return (null, "This is not a valid domain name."); }

        if (ascii.Length > MaxLength) return (null, "This domain name is too long (at most 253 characters).");
        if (IPAddress.TryParse(ascii, out _)) return (null, "IP addresses cannot be used; enter a domain name such as app.example.com.");

        var labels = ascii.Split('.');
        if (labels.Length < 2) return (null, "Enter a full domain name such as example.com or app.example.com.");
        foreach (var label in labels)
            if (!LabelPattern().IsMatch(label)) return (null, $"'{label}' is not a valid part of a domain name (letters, digits and hyphens; at most 63 characters; no hyphen at either end).");
        var tld = labels[^1];
        if (tld.All(char.IsAsciiDigit)) return (null, "This is not a valid domain name.");
        if (SpecialUseTlds.Contains(tld)) return (null, $"'.{tld}' names are not public on the internet and cannot be used.");

        foreach (var suffix in reservedSuffixes)
        {
            var s = suffix.Trim().TrimEnd('.').ToLowerInvariant();
            if (s.Length == 0) continue;
            if (ascii == s || ascii.EndsWith("." + s, StringComparison.Ordinal))
                return (null, $"Names under {s} belong to AWID and cannot be added; your deployment already has its own address there.");
        }
        return (ascii, null);
    }

    /// <summary>Whether <paramref name="hostname"/> is ALREADY a normalised, acceptable custom host name (what a route may carry).</summary>
    public static bool IsNormalized(string? hostname, IEnumerable<string> reservedSuffixes) =>
        hostname is not null && Normalize(hostname, reservedSuffixes) is ({ } normalized, null) && normalized == hostname;
}
