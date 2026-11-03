using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Awid.Tests.Cli;

/// <summary>
/// install.ps1 downloads what .github/workflows/release.yml publishes. These checks keep the two in step and
/// pin the installer's safety properties; the installer's behaviour itself needs Windows and a real release.
/// </summary>
public sealed class DistributionTests
{
    [Fact]
    public void Installer_and_release_workflow_agree_on_the_asset_names()
    {
        var installer = File.ReadAllText(RepoFile("install.ps1"));
        var workflow = File.ReadAllText(RepoFile(".github/workflows/release.yml"));

        Assert.Contains("$archiveName = \"awid-$releaseVersion-win-$arch.zip\"", installer);
        Assert.Contains("$checksumName = \"$archiveName.sha256\"", installer);
        Assert.Contains("$name = \"awid-$env:VERSION-win-x64.zip\"", workflow);
        Assert.Contains("\"$zip.sha256\"", workflow);
        Assert.Contains("Join-Path $stage 'awid.exe'", workflow);
        Assert.Contains("$ExeName = 'awid.exe'", installer);
        Assert.Contains(@"Join-Path $env:LOCALAPPDATA 'AWID\bin'", installer);
    }

    [Fact]
    public void Installer_downloads_only_over_https_from_this_repository_and_never_elevates()
    {
        var code = Code(File.ReadAllText(RepoFile("install.ps1")));

        // Every URL except the '<your-gateway>' placeholder in the next-steps hint.
        var urls = Regex.Matches(code, @"\bhttps?://(?!<)[^\s""']+").Select(m => m.Value).ToArray();
        Assert.NotEmpty(urls);
        Assert.All(urls, url => Assert.True(
            url.StartsWith("https://api.github.com/repos/$Repository", StringComparison.Ordinal)
            || url.StartsWith("https://github.com/$Repository", StringComparison.Ordinal),
            $"unexpected URL in installer: {url}"));
        Assert.Contains("$Repository = 'B4drEddine0/AWID'", code);

        Assert.DoesNotContain("RunAs", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Start-Process", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Invoke-Expression", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"(?i)\biex\b", code);
        Assert.DoesNotMatch(@"(?im)^\s*exit\b", code);   // 'irm | iex' would close the user's window
        Assert.Contains("Assert-Checksum", code);
    }

    [Fact]
    public void Installer_is_ascii_so_windows_powershell_reads_it_correctly()
    {
        // Windows PowerShell 5.1 decodes a script without a BOM using the ANSI code page.
        var bytes = File.ReadAllBytes(RepoFile("install.ps1"));
        Assert.All(bytes, b => Assert.True(b < 0x80, "install.ps1 must contain only ASCII characters"));
    }

    [Fact]
    public void Release_workflow_has_least_privilege_and_ships_no_debug_files()
    {
        var workflow = File.ReadAllLines(RepoFile(".github/workflows/release.yml"));

        var topLevel = Array.IndexOf(workflow, "permissions:");
        Assert.True(topLevel >= 0, "release.yml needs a top-level permissions block");
        Assert.Equal("  contents: read", workflow[topLevel + 1]);
        Assert.Single(workflow, line => line.Contains("contents: write"));
        Assert.DoesNotContain(workflow, line => Regex.IsMatch(line, @"^\s+(id-token|packages|actions|pull-requests):\s*write"));

        var text = string.Join('\n', workflow);
        Assert.Contains("-p:DebugType=none", text);
        Assert.Contains("-p:PublishSingleFile=true", text);
        Assert.Contains("--self-contained true", text);
        Assert.Contains("tags: ['v*']", text);
    }

    [Fact]
    public void Cli_project_builds_awid_exe_with_the_product_name_the_installer_and_release_check()
    {
        var project = File.ReadAllText(RepoFile("Awid.Cli/Awid.Cli.csproj"));
        Assert.Contains("<ToolCommandName>awid</ToolCommandName>", project);
        Assert.Contains("<AssemblyName>awid</AssemblyName>", project);

        var product = Regex.Match(project, "<Product>([^<]+)</Product>").Groups[1].Value;
        Assert.Equal("AWID CLI", product);
        Assert.Contains($"$ProductName = '{product}'", File.ReadAllText(RepoFile("install.ps1")));
        Assert.Contains($"-cne '{product}'", File.ReadAllText(RepoFile(".github/workflows/release.yml")));
    }

    // The installer without comment lines and the comment-based help block.
    private static string Code(string script) =>
        string.Join('\n', Regex.Replace(script, @"<#.*?#>", "", RegexOptions.Singleline)
            .Split('\n')
            .Where(line => !line.TrimStart().StartsWith('#')));

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));
}
