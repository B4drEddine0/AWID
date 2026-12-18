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
        var installerSh = File.ReadAllText(RepoFile("install.sh"));
        var workflow = File.ReadAllText(RepoFile(".github/workflows/release.yml"));

        // Windows installer and workflow
        Assert.Contains("$archiveName = \"awid-$releaseVersion-win-$arch.zip\"", installer);
        Assert.Contains("$checksumName = \"$archiveName.sha256\"", installer);
        Assert.Contains("$name = \"awid-$env:VERSION-win-x64.zip\"", workflow);
        Assert.Contains("\"$zip.sha256\"", workflow);
        Assert.Contains("Join-Path $stage 'awid.exe'", workflow);
        Assert.Contains("$ExeName = 'awid.exe'", installer);
        Assert.Contains(@"Join-Path $env:LOCALAPPDATA 'AWID\bin'", installer);

        // Unix installer and workflow
        Assert.Contains("archive_name=\"awid-$release_version-$PLATFORM_RID.tar.gz\"", installerSh);
        Assert.Contains("checksum_name=\"$archive_name.sha256\"", installerSh);
        Assert.Contains("name=\"awid-$VERSION-$RID.tar.gz\"", workflow);
        Assert.Contains("printf '%s  %s\\n' \"$hash\" \"$name\"", workflow);
        Assert.Contains("EXE_NAME='awid'", installerSh);
        Assert.Contains("${HOME:-/tmp}/.local/bin", installerSh);
    }

    [Fact]
    public void Installer_downloads_only_over_https_from_awid_dev_and_never_elevates()
    {
        var code = Code(File.ReadAllText(RepoFile("install.ps1")));

        var urls = Regex.Matches(code, @"\bhttps?://[^\s""']+").Select(m => m.Value).ToArray();
        Assert.NotEmpty(urls);
        Assert.All(urls, url => Assert.True(url.StartsWith("https://awid.dev/", StringComparison.Ordinal), $"unexpected URL in installer: {url}"));
        Assert.Contains("$ReleasesBase = 'https://awid.dev/releases'", code);
        Assert.DoesNotMatch(@"(?i)github", File.ReadAllText(RepoFile("install.ps1")));
        // awid.dev is the default gateway: onboarding never asks ordinary users to configure another one.
        Assert.Contains("Write-Host 'Next steps:'", code);
        Assert.DoesNotContain("config set gateway", code);

        Assert.DoesNotContain("RunAs", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Start-Process", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Invoke-Expression", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"(?i)\biex\b", code);
        Assert.DoesNotMatch(@"(?im)^\s*exit\b", code);   // 'irm | iex' would close the user's window
        Assert.Contains("Assert-Checksum", code);
    }

    [Fact]
    public void Installer_builds_every_download_url_itself_and_cross_checks_the_manifest()
    {
        var code = Code(File.ReadAllText(RepoFile("install.ps1")));

        // Metadata: latest.json, or the manifest of the requested version, under the fixed base.
        Assert.Contains("\"$ReleasesBase/v/$RequestedVersion/manifest.json\"", code);
        Assert.Contains("\"$ReleasesBase/latest.json\"", code);
        // Downloads: built from the base and the version only. The manifest names files, never locations.
        Assert.Contains("$archiveUrl = \"$ReleasesBase/v/$releaseVersion/$archiveName\"", code);
        Assert.Contains("$checksumUrl = \"$ReleasesBase/v/$releaseVersion/$checksumName\"", code);
        Assert.DoesNotMatch(@"\$(manifest|archiveEntry|entry)\.(url|href|location|download)", code);
        Assert.Matches(@"Save-File \$archiveUrl ", code);
        Assert.Matches(@"Save-File \$checksumUrl ", code);
        Assert.Equal(2, Regex.Matches(code, @"Save-File \$").Count);

        // The version in the URL is checked first, so a manifest cannot add path segments to it.
        Assert.Contains("$releaseVersion -notmatch '^\\d+\\.\\d+\\.\\d+(-[0-9A-Za-z.-]+)?$'", code);
        // A requested version must be the one described; schema, checksum and size must be present and well formed.
        Assert.Contains("$declared -cne $RequestedVersion", code);
        Assert.Contains("$Manifest.schema -ne 1", code);
        Assert.Contains("'^[0-9a-f]{64}$'", code);
        // The .sha256 file and the manifest must agree, and the size must match, before anything is extracted.
        Assert.Contains("$expected -ne $ManifestSha256", code);
        Assert.Contains("Assert-Checksum $archivePath $checksumPath $archiveName ([long]$archiveEntry.size) ([string]$archiveEntry.sha256)", code);
        Assert.True(code.IndexOf("Assert-Checksum $archivePath", StringComparison.Ordinal) < code.IndexOf("Expand-Executable $archivePath", StringComparison.Ordinal));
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
        Assert.DoesNotContain(workflow, line => Regex.IsMatch(line, @"^\s+(packages|actions|pull-requests):\s*write"));
        // No OIDC here: this workflow runs for a tag, and Azure trusts main only. Publishing runs from main
        // afterwards (publish-release.yml, workflow_run), so no reusable-workflow call may bring it back here.
        Assert.DoesNotContain(workflow, line => Regex.IsMatch(line, @"^\s+id-token:"));
        Assert.DoesNotContain(workflow, line => line.Contains("publish-release.yml") && line.TrimStart().StartsWith("uses:"));
        Assert.Equal("name: Release", workflow[0]);   // publish-release.yml's workflow_run trigger names it

        var text = string.Join('\n', workflow);
        Assert.Contains("-p:DebugType=none", text);
        Assert.Contains("-p:PublishSingleFile=true", text);
        Assert.Contains("--self-contained true", text);
        Assert.Contains("tags: ['v*']", text);
        // All five target platforms are in the matrix.
        Assert.Contains("win-x64", text);
        Assert.Contains("linux-x64", text);
        Assert.Contains("linux-arm64", text);
        Assert.Contains("osx-x64", text);
        Assert.Contains("osx-arm64", text);
    }

    [Fact]
    public void Only_the_publish_job_and_the_audience_bound_preflight_can_request_an_oidc_token()
    {
        // Azure trusts every job that runs on main with a token, so no other workflow or job may ask for one. The
        // preflight may, because it only ever requests a token for an audience Azure does not accept.
        var holders = Directory.GetFiles(RepoFile(".github/workflows"), "*.yml")
            .SelectMany(file => File.ReadAllLines(file).Select(line => (File: Path.GetFileName(file), Line: line)))
            .Where(entry => Regex.IsMatch(entry.Line, @"^\s*id-token:|write-all"))
            .ToList();
        Assert.Equal(["oidc-preflight.yml", "package-managers.yml", "publish-release.yml"], holders.Select(h => h.File).Order());
        Assert.All(holders, holder => Assert.Matches(@"^      id-token: write\s", holder.Line));   // job level only

        // package-managers.yml: only the NuGet job, and only inside the 'nuget' environment, whose OIDC subject (repo:...:environment:nuget) Azure does not trust.
        var packaging = File.ReadAllLines(RepoFile(".github/workflows/package-managers.yml"));
        var holder = Array.FindIndex(packaging, line => Regex.IsMatch(line, @"^\s*id-token:"));
        var jobStart = Array.FindLastIndex(packaging, holder, line => Regex.IsMatch(line, @"^  [a-z-]+:\s*$"));
        Assert.Equal("  nuget-publish:", packaging[jobStart]);
        Assert.Contains("    environment: nuget", packaging[jobStart..holder]);

        foreach (var (file, job) in new[] { ("publish-release.yml", "  publish:"), ("oidc-preflight.yml", "  preflight:") })
        {
            var workflow = File.ReadAllLines(RepoFile($".github/workflows/{file}"));
            var jobs = Array.IndexOf(workflow, "jobs:");
            Assert.Single(workflow.Skip(jobs + 1), line => Regex.IsMatch(line, @"^  [a-z-]+:\s*$"));   // one job only
            Assert.Contains(job, workflow);
        }
    }

    [Fact]
    public void Oidc_preflight_shows_only_public_claims_and_never_reaches_azure()
    {
        var workflow = File.ReadAllLines(RepoFile(".github/workflows/oidc-preflight.yml"));
        var text = string.Join('\n', workflow);

        Assert.Contains("on:\n  workflow_dispatch:\n\npermissions: {}", text);
        Assert.Contains("    if: github.ref == 'refs/heads/main'", workflow);
        Assert.DoesNotContain("${{", text);
        Assert.DoesNotMatch(@"(?i)azure/login|AzureADTokenExchange|\baz |secrets\.|vars\.|actions/checkout|uses:", text);

        // The token: an audience nobody trusts, masked at once, never echoed; only six claims leave the step.
        var request = Assert.Single(workflow, line => line.Contains("$ACTIONS_ID_TOKEN_REQUEST_URL"));
        Assert.Contains("&audience=awid-oidc-preflight\"", request);
        Assert.True(text.IndexOf("echo \"::add-mask::$jwt\"") < text.IndexOf("echo \"$claims\""));
        Assert.Contains("jq '{iss, sub, aud, ref, event_name, workflow_ref}'", text);
        Assert.DoesNotContain(workflow, line => Regex.IsMatch(line, @"^\s*(echo|printf|cat)\b")
            && Regex.IsMatch(line, @"\$\{?(jwt|payload)") && !line.Contains("::add-mask::"));
        Assert.DoesNotMatch(@"set -x|ACTIONS_ID_TOKEN_REQUEST_TOKEN[^\n]*echo|echo[^\n]*ACTIONS_ID_TOKEN_REQUEST", text);
    }

    [Fact]
    public void Publish_workflow_runs_from_main_after_a_successful_release_and_signs_in_with_oidc_only()
    {
        var workflow = File.ReadAllLines(RepoFile(".github/workflows/publish-release.yml"));
        var text = string.Join('\n', workflow);

        var topLevel = Array.IndexOf(workflow, "permissions:");
        Assert.Equal("  contents: read", workflow[topLevel + 1]);
        Assert.Single(workflow, line => Regex.IsMatch(line, @"^\s+id-token:\s*write"));
        Assert.DoesNotContain(workflow, line => Regex.IsMatch(line, @"^\s+(contents|packages|actions|pull-requests):\s*write"));

        // Triggers: the Release workflow's completion, or a manual run. No reusable-workflow call (it would carry the
        // tag's ref) and no deployment environment (not available for private repositories on GitHub Free).
        Assert.Contains("  workflow_run:\n    workflows: [Release]\n    types: [completed]", text);
        Assert.Contains("  workflow_dispatch:", workflow);
        Assert.DoesNotContain("workflow_call", text);
        Assert.DoesNotContain(workflow, line => Regex.IsMatch(line, @"^\s+environment:"));
        Assert.DoesNotMatch(@"pull_request|push:", text);

        // Main only, and only for a successful tag push of this repository.
        Assert.Contains("github.ref == 'refs/heads/main'", text);
        Assert.Contains("github.event.workflow_run.conclusion == 'success'", text);
        Assert.Contains("github.event.workflow_run.event == 'push'", text);
        Assert.Contains("github.event.workflow_run.head_repository.full_name == github.repository", text);

        // The upstream run is re-checked from GitHub's API: workflow id and path, event, conclusion, commit, tag.
        Assert.Contains("gh api \"repos/$repo/actions/workflows/release.yml\" --jq '.id'", text);
        foreach (var condition in new[]
        {
            ".workflow_id == $wid", ".path == \".github/workflows/release.yml\"", ".event == \"push\"",
            ".conclusion == \"success\"", ".head_sha == $sha", ".head_branch == $tag", ".head_repository.full_name == $repo",
        })
            Assert.Contains(condition, text);
        Assert.Contains("gh api \"repos/$repo/compare/$sha...main\"", text);
        Assert.Contains(".draft == false and .prerelease == $pre", text);
        // Exactly the ten release files (five platforms × archive + checksum), all uploaded. Both sides parenthesised:
        // "|" binds loosest in jq, and without them ".assets" was evaluated on the list of names, so the check failed
        // for every release (PublishWorkflowJqTests runs these programs).
        Assert.Contains("\"win-x64.zip\",\"linux-x64.tar.gz\",\"linux-arm64.tar.gz\",\"osx-x64.tar.gz\",\"osx-arm64.tar.gz\"", text);
        Assert.Contains("($plat | map(. as $p | [\"awid-\\($v)-\\($p)\", \"awid-\\($v)-\\($p).sha256\"]) | flatten | sort)", text);
        Assert.DoesNotContain("| sort == (", text);
        // Asset provenance: uploaded by GitHub Actions within the upstream run, not changed since.
        Assert.Contains(".uploader.login == \"github-actions[bot]\"", text);
        Assert.Contains("(.created_at | fromdateiso8601) >= ($from | fromdateiso8601)", text);
        Assert.Contains("(.updated_at | fromdateiso8601) <= ($to | fromdateiso8601)", text);

        // Event data reaches scripts through the environment only, never interpolated into a run: block.
        Assert.All(workflow.Where(line => line.Contains("${{")), line =>
            Assert.Matches(@"^\s+(TAG|UPSTREAM_RUN_ID|GH_TOKEN|CONTAINER_URL|PUBLIC_URL|client-id|tenant-id): ", line));

        // Files come from this repository's release by tag; no URL from an input.
        Assert.Contains("gh release download \"$TAG\" --repo \"$GITHUB_REPOSITORY\"", text);
        Assert.DoesNotMatch(@"(?i)(curl|wget|Invoke-WebRequest)[^\n]*\$\{?(TAG|inputs)", text);

        // The token's subject is checked before Azure sees it; it is exactly what the federated credential trusts:
        // GitHub's immutable format (repository created and renamed after 2026-07-15), never the name-only one.
        Assert.Contains("expected=\"repo:$GITHUB_REPOSITORY_OWNER@$GITHUB_REPOSITORY_OWNER_ID/${GITHUB_REPOSITORY#*/}@$GITHUB_REPOSITORY_ID:ref:refs/heads/main\"", text);
        Assert.DoesNotContain("expected=\"repo:$GITHUB_REPOSITORY:ref:", text);
        // Every workflow on main shares the subject, so the token must also name this workflow file on main.
        Assert.Contains("--arg wf \"$GITHUB_REPOSITORY/.github/workflows/publish-release.yml@refs/heads/main\"", text);
        Assert.Contains(".workflow_ref == $wf and .ref == \"refs/heads/main\"", text);
        Assert.True(text.IndexOf("name: Check the OIDC subject") < text.IndexOf("uses: azure/login@v2"));
        Assert.Contains("echo \"::add-mask::$jwt\"", text);
        var docs = File.ReadAllText(RepoFile("docs/distribution.md"));
        Assert.Contains("repo:B4drEddine0@125462180/AWID@<repository-id>:ref:refs/heads/main", docs);
        Assert.DoesNotContain("repo:B4drEddine0/AWID:ref:", docs);

        Assert.Contains("uses: azure/login@v2", text);
        // No stored Azure credential: identifiers come from environment variables, the token from the OIDC login.
        Assert.DoesNotMatch(@"(?i)client-secret|AZURE_CREDENTIALS|secrets\.AZURE|account-key|sas", text);
        Assert.Contains("echo \"::add-mask::$token\"", text);
        Assert.Contains("--installer install.ps1", text);
        Assert.Contains("--installer-sh install.sh", text);
        Assert.Contains("group: publish-releases", text);
        Assert.Contains("cancel-in-progress: false", text);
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
