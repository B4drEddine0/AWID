using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Awid.Tests.Deploy;

/// <summary>
/// The production Caddyfile serves https://awid.dev/install.ps1 and /releases/* from release storage. Its site
/// block also covers every tunnel subdomain, so these checks pin that the distribution routes match the exact
/// apex host only, run before the gateway, and pass nothing but plain reads to storage. (CI runs
/// 'caddy validate' on the same file with the pinned Caddy image.)
/// </summary>
public sealed class CaddyfileTests
{
    private static readonly string Caddyfile = File.ReadAllText(RepoFile("deploy/Caddyfile"));

    [Fact]
    public void Distribution_routes_match_only_the_exact_apex_host()
    {
        var matcher = Block("@distribution");
        Assert.Contains("host {$PUBLIC_DOMAIN}", matcher);
        Assert.DoesNotContain("*", Regex.Match(matcher, @"host ([^\n]+)").Groups[1].Value);   // never *.{$PUBLIC_DOMAIN}
        Assert.Single(Regex.Matches(matcher, @"^\s*host ", RegexOptions.Multiline));
        Assert.Contains("path /install.ps1 /install.sh /releases/*", matcher);

        // The site block covers the tunnel hosts too; nothing else may route to storage.
        Assert.Single(Regex.Matches(Caddyfile, @"RELEASES_ORIGIN"));
        Assert.Single(Regex.Matches(Caddyfile, @"handle @distribution"));
    }

    [Fact]
    public void Distribution_is_handled_before_the_gateway_and_everything_else_still_reaches_it()
    {
        var distribution = Caddyfile.IndexOf("handle @distribution", StringComparison.Ordinal);
        var fallback = Caddyfile.IndexOf("\thandle {", StringComparison.Ordinal);
        Assert.True(distribution > 0 && fallback > distribution, "the distribution handle must come before the catch-all handle");
        Assert.Contains("reverse_proxy gateway:8080", Block("\thandle {"));
        // handle blocks are mutually exclusive: a request takes exactly one of the two paths.
        Assert.DoesNotMatch(@"(?m)^\t(route|handle_path) ", Caddyfile);
    }

    [Fact]
    public void Storage_sees_only_plain_reads_of_the_releases_container()
    {
        var handler = Block("handle @distribution");
        Assert.Contains("@readonly method GET HEAD", handler);
        Assert.Contains("respond 405", handler);
        // Both installers and /releases/* map into the container; every query string is dropped.
        Assert.Contains("rewrite /install.ps1 /releases/install.ps1?", handler);
        Assert.Contains("rewrite /install.sh /releases/install.sh?", handler);
        Assert.Contains("rewrite * {path}?", handler);
        Assert.Contains("reverse_proxy https://{$RELEASES_ORIGIN}", handler);
        Assert.Contains("header_up Host {upstream_hostport}", handler);
        Assert.Contains("header_up -Authorization", handler);
        Assert.Contains("header_up -Cookie", handler);
        Assert.Contains("header_down -x-ms-*", handler);
    }

    [Fact]
    public void Compose_passes_a_placeholder_origin_until_one_is_configured()
    {
        var compose = File.ReadAllText(RepoFile("deploy/docker-compose.yml"));
        Assert.Contains("RELEASES_ORIGIN: ${RELEASES_ORIGIN:-releases.invalid}", compose);
    }

    /// <summary>
    /// The block that opens on the first line containing <paramref name="start"/>, up to the closing brace at the
    /// same indentation (the Caddyfile is indented with tabs, one per level).
    /// </summary>
    private static string Block(string start)
    {
        var lines = Caddyfile.Replace("\r\n", "\n").Split('\n');
        var first = Array.FindIndex(lines, l => l.Contains(start, StringComparison.Ordinal));
        Assert.True(first >= 0, $"'{start}' not found in deploy/Caddyfile");
        var indent = lines[first][..(lines[first].Length - lines[first].TrimStart('\t').Length)];
        var last = Array.FindIndex(lines, first + 1, l => l == indent + "}");
        Assert.True(last > first, $"no closing brace for '{start}'");
        return string.Join('\n', lines[first..(last + 1)]);
    }

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));
}
