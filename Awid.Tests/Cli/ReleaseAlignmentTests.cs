using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Awid.Tests.Cli;

/// <summary>
/// The version of the CLI is stated in several places that must say the same thing. A published release is immutable, so a label that drifts cannot be repaired afterwards: until
/// 2026-11-26 the source of the CLI carried the Deploy commands under the label 0.1.4 while the published 0.1.4 had none (two different binaries, one version). These checks make
/// that kind of drift fail the build, before a tag exists.
/// </summary>
public sealed class ReleaseAlignmentTests
{
    private static readonly Regex SemVer = new(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(-[0-9A-Za-z.-]+)?$", RegexOptions.Compiled);

    private static string CliVersion()
    {
        var match = Regex.Match(File.ReadAllText(RepoFile("Awid.Cli/Awid.Cli.csproj")), @"<Version>([^<]+)</Version>");
        Assert.True(match.Success, "Awid.Cli.csproj has no <Version>.");
        return match.Groups[1].Value.Trim();
    }

    [Fact]
    public void The_cli_version_is_a_semantic_version_that_release_yml_can_match_to_a_tag()
    {
        var version = CliVersion();

        Assert.Matches(SemVer, version);
        // release.yml accepts only v<major>.<minor>.<patch>[-<prerelease>] and compares it with this very value.
        Assert.Contains("dotnet msbuild Awid.Cli/Awid.Cli.csproj -getProperty:Version", File.ReadAllText(RepoFile(".github/workflows/release.yml")));
    }

    [Fact]
    public void The_website_shows_the_cli_version_the_project_declares()
    {
        var shown = Regex.Match(File.ReadAllText(RepoFile("dashboard/src/cliVersion.ts")), "export const CLI_VERSION = \"([^\"]+)\";");

        Assert.True(shown.Success, "dashboard/src/cliVersion.ts must export CLI_VERSION as a string literal.");
        Assert.Equal(CliVersion(), shown.Groups[1].Value);
    }

    [Theory]
    [InlineData("dashboard/src/docs/pages.tsx")]
    [InlineData("dashboard/src/site/Steps.tsx")]
    public void The_website_sources_take_the_cli_version_from_one_place_and_hard_code_none(string file)
    {
        var text = File.ReadAllText(RepoFile(file));

        Assert.Contains("CLI_VERSION", text);
        // A literal version next to the things the pages quote ("awid 0.2.0", "awid-0.2.0-win-x64.zip", "-Version 0.2.0", "-v 0.2.0") would drift from the CLI again.
        Assert.DoesNotMatch(@"awid[ -]\d+\.\d+\.\d+", text);
        Assert.DoesNotMatch(@"(-Version|-v|--version) \d+\.\d+\.\d+", text);
        Assert.DoesNotMatch(@"CLI \d+\.\d+\.\d+ is installed", text);
    }

    [Fact]
    public void The_changelog_has_an_entry_for_the_version_being_released()
    {
        var version = CliVersion();
        var changelog = File.ReadAllText(RepoFile("CHANGELOG.md"));

        // README.md, "Releasing a new CLI version", step 1: set <Version> and add the version to CHANGELOG.md.
        Assert.Matches($@"(?m)^## {Regex.Escape(version)}\s*$", changelog);
    }

    [Fact]
    public void The_deploy_package_version_is_a_semantic_version_with_a_single_source()
    {
        var version = File.ReadAllText(RepoFile("deploy-vm/package/VERSION")).Trim();

        Assert.Matches(SemVer, version);
        Assert.False(File.Exists(RepoFile("deploy-vm/package/VERSION.txt")), "the package version has one source: deploy-vm/package/VERSION");
    }

    /// <summary>
    /// A tag build runs the same tests as CI and fails on any skipped test (nothing may silently not run). The Caddy and ufw integration tests only run when the workflow provides
    /// a real Caddy and the stock ufw files, so release.yml must provide them exactly as ci.yml does, and must allow exactly the same skips. Before this check release.yml required
    /// zero skips without providing either, so the first tag after those tests were added would have failed its own test job (found 2026-11-26, rehearsed on Linux: 18 skips).
    /// </summary>
    [Fact]
    public void The_release_test_job_has_the_same_integration_infrastructure_and_skip_allow_list_as_ci()
    {
        var ci = File.ReadAllText(RepoFile(".github/workflows/ci.yml")).Replace("\r\n", "\n");
        var release = File.ReadAllText(RepoFile(".github/workflows/release.yml")).Replace("\r\n", "\n");

        foreach (var marker in new[] { "AWID_TEST_CADDY_ADMIN=127.0.0.1:2019", "AWID_TEST_UFW_DIR=$ufwdir", "caddy:2.11.7", "AWID_TEST_POSTGRES:" })
        {
            Assert.Contains(marker, ci);
            Assert.Contains(marker, release);
        }

        static string[] AllowedSkips(string workflow)
        {
            var block = Regex.Match(workflow, @"ALLOWED_SKIPS = \{(?<names>.*?)\}", RegexOptions.Singleline);
            Assert.True(block.Success, "a workflow has no ALLOWED_SKIPS");
            return Regex.Matches(block.Groups["names"].Value, "\"([^\"]+)\"").Select(m => m.Groups[1].Value).Order().ToArray();
        }

        Assert.Equal(AllowedSkips(ci), AllowedSkips(release));
        Assert.DoesNotContain("test \"${executed}\" = \"${total}\"", release);   // the old zero-skips rule that the missing infrastructure made impossible to meet
    }

    [Fact]
    public void The_deploy_documentation_names_only_subcommands_the_cli_has()
    {
        var cli = File.ReadAllText(RepoFile("Awid.Cli/Deploy/DeployCommand.cs"));
        var docs = File.ReadAllText(RepoFile("dashboard/src/docs/pages.tsx")) + File.ReadAllText(RepoFile("README.md"));

        var documented = Regex.Matches(docs, @"awid deploy ([a-z]+)(?: ([a-z]+))?").Select(m => m.Groups[1].Value).Distinct().ToArray();

        Assert.NotEmpty(documented);
        foreach (var subcommand in documented)
            Assert.True(Regex.IsMatch(cli, $@"awid deploy {subcommand}\b"), $"'awid deploy {subcommand}' is documented but the CLI help does not have it");
    }

    [Fact]
    public void The_readme_release_instructions_cover_every_platform_the_workflow_builds()
    {
        var readme = File.ReadAllText(RepoFile("README.md"));
        var workflow = File.ReadAllText(RepoFile(".github/workflows/release.yml"));
        var platforms = Regex.Matches(workflow, @"- rid: ([a-z0-9-]+)").Select(m => m.Groups[1].Value).ToArray();

        Assert.Equal(["win-x64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64"], platforms);
        foreach (var platform in platforms) Assert.Contains(platform, readme);
        Assert.Contains("install.sh", readme);
        Assert.Contains("dashboard/src/cliVersion.ts", readme);                      // the step that keeps the website's examples in step
        Assert.DoesNotContain("There are no Linux or macOS release builds", readme);     // stale since 0.1.x
        Assert.DoesNotContain("Publishes a self-contained single-file `win-x64` executable", readme);
    }

    [Fact]
    public void The_publish_workflow_expects_exactly_the_platforms_the_release_workflow_builds()
    {
        var publish = File.ReadAllText(RepoFile(".github/workflows/publish-release.yml"));
        var release = File.ReadAllText(RepoFile(".github/workflows/release.yml"));
        var built = Regex.Matches(release, @"- rid: ([a-z0-9-]+)").Select(m => m.Groups[1].Value).Order().ToArray();
        var expectedList = Regex.Match(publish, @"\[(?<l>""win-x64\.zip""[^\]]*)\] as \$plat").Groups["l"].Value;
        var expected = Regex.Matches(expectedList, @"""([a-z0-9-]+)(?:\.zip|\.tar\.gz)""").Select(m => m.Groups[1].Value).Order().ToArray();

        Assert.NotEmpty(expected);
        Assert.Equal(built, expected);
    }

    [Fact]
    public void The_release_and_ci_workflows_use_the_same_versions_of_the_shared_actions()
    {
        var ci = File.ReadAllText(RepoFile(".github/workflows/ci.yml"));
        var release = File.ReadAllText(RepoFile(".github/workflows/release.yml"));

        foreach (var action in new[] { "actions/checkout", "actions/setup-dotnet", "actions/upload-artifact" })
        {
            var inCi = Regex.Matches(ci, Regex.Escape(action) + @"@(v\d+)").Select(m => m.Groups[1].Value).Distinct().ToArray();
            var inRelease = Regex.Matches(release, Regex.Escape(action) + @"@(v\d+)").Select(m => m.Groups[1].Value).Distinct().ToArray();
            Assert.Equal(inCi, inRelease);
        }
        Assert.Contains("dotnet-version: 10.0.x", ci);
        Assert.Contains("dotnet-version: 10.0.x", release);
        Assert.Contains("postgres:18", ci);
        Assert.Contains("postgres:18", release);
    }

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));
}
