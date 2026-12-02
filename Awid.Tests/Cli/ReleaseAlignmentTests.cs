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

    /// <summary>
    /// The Docker smoke tests build real images (25 minutes or more cold) and only run when AWID_DOCKER_SMOKE=1, which only the Docker smoke tests workflow sets. Any other
    /// workflow that runs them reports them as skipped, and both ci.yml and release.yml fail on a skipped test that is not allow-listed (found 2026-12-02: release.yml ran all
    /// 20 and would have failed a tag build). So the Linux test step must exclude the category in BOTH workflows, identically, every smoke test class must carry the trait the
    /// filter relies on, and the one workflow that runs them must select exactly that category.
    /// </summary>
    [Fact]
    public void Only_the_docker_smoke_workflow_runs_the_docker_smoke_tests_and_ci_and_release_exclude_them_identically()
    {
        var ci = File.ReadAllText(RepoFile(".github/workflows/ci.yml")).Replace("\r\n", "\n");
        var release = File.ReadAllText(RepoFile(".github/workflows/release.yml")).Replace("\r\n", "\n");
        var smoke = File.ReadAllText(RepoFile(".github/workflows/docker-smoke.yml")).Replace("\r\n", "\n");

        // The Linux test step: the one that is followed by the skip check. (ci.yml's Windows job and release.yml's Windows build run without a skip check, and skip these tests harmlessly.)
        static string LinuxTestStep(string workflow)
        {
            var match = Regex.Match(workflow, @"(?s)      - name: Run the tests \(all but the Docker smoke tests[^\n]*\n        run: dotnet test Awid\.slnx[^\n]*\n(?=      - name: Fail on any skipped test)");
            Assert.True(match.Success, "a workflow's Linux test step must be named 'Run the tests (all but the Docker smoke tests ...' and be followed by the skipped-test check");
            return match.Value;
        }

        var ciStep = LinuxTestStep(ci);
        Assert.Equal(ciStep, LinuxTestStep(release));
        Assert.Contains("--filter \"Category!=DockerSmoke\"", ciStep);

        // Every smoke test class has the trait (a new class without it would run in, and fail, the release job).
        var testDir = RepoFile("Awid.Tests/Cli/Init");
        var smokeFiles = Directory.GetFiles(testDir, "*.cs").Where(f => Regex.IsMatch(File.ReadAllText(f), @"\[DockerSmoke(Fact|Theory)\]")).ToList();
        Assert.NotEmpty(smokeFiles);
        foreach (var file in smokeFiles)
            Assert.True(File.ReadAllText(file).Contains("[Trait(\"Category\", \"DockerSmoke\")]"), $"{Path.GetFileName(file)} uses [DockerSmokeFact/Theory] but its class has no [Trait(\"Category\", \"DockerSmoke\")], so the CI and release filters would not exclude it");

        // The workflow that does run them selects exactly the category and sets the switch that un-skips them; no other workflow sets that switch.
        Assert.Contains("--filter \"Category=DockerSmoke\"", smoke);
        Assert.Contains("AWID_DOCKER_SMOKE: \"1\"", smoke);
        Assert.DoesNotContain("AWID_DOCKER_SMOKE", ci);
        Assert.DoesNotContain("AWID_DOCKER_SMOKE", release);
    }

    /// <summary>
    /// The custom-domain Caddy tests need more than the admin API: the HTTPS listener (published as 8443), a Caddy that issues its certificates from its own internal CA
    /// (<c>local_certs</c>, never Let's Encrypt for names the test does not own) and the container's name (the access-log test reads that container's output). A tag build
    /// fails on any skipped test, so a release.yml that provides less than ci.yml fails the release's own test job (found 2026-12-02: three tests skipped). The whole step must
    /// therefore be the same in both workflows, every variable it exports must be one the tests read, and its Caddyfile substitutions must still match deploy-vm/Caddyfile.
    /// </summary>
    [Fact]
    public void The_release_and_ci_workflows_start_the_real_caddy_identically_so_the_custom_domain_tests_run_in_both()
    {
        var ci = File.ReadAllText(RepoFile(".github/workflows/ci.yml")).Replace("\r\n", "\n");
        var release = File.ReadAllText(RepoFile(".github/workflows/release.yml")).Replace("\r\n", "\n");

        static string Step(string workflow, string name)
        {
            var match = Regex.Match(workflow, @"(?s)      - name: " + Regex.Escape(name) + @"\n.*?(?=\n      - )");
            Assert.True(match.Success, $"a workflow has no step '{name}'");
            return match.Value;
        }

        const string StepName = "Start a real Caddy for the Caddy admin integration tests";
        var ciStep = Step(ci, StepName);
        var releaseStep = Step(release, StepName);

        // 1. The same step, character for character: nothing can be added to one workflow and forgotten in the other.
        Assert.Equal(ciStep, releaseStep);

        // 2. Each setting the Caddy tests depend on is there (so reverting it in BOTH workflows at once is caught too).
        foreach (var setting in new[]
        {
            "tls internal",                                                        // certificates from Caddy's internal CA instead of the Cloudflare DNS challenge
            "\\tlocal_certs\\n",                                                   // ... also for the names the custom-domain tests use
            "-p 127.0.0.1:2019:2019 -p 127.0.0.1:8443:443",                        // the admin API and the HTTPS listener
            "echo \"AWID_TEST_CADDY_ADMIN=127.0.0.1:2019\" >> \"$GITHUB_ENV\"",
            "echo \"AWID_TEST_CADDY_HTTPS=127.0.0.1:8443\" >> \"$GITHUB_ENV\"",
            "echo \"AWID_TEST_CADDY_CONTAINER=caddy-itest\" >> \"$GITHUB_ENV\"",
        })
        {
            Assert.Contains(setting, ciStep);
            Assert.Contains(setting, releaseStep);
        }

        // 3. The values agree with each other: the container is the one that is started, the HTTPS variable names the port that is published.
        Assert.Equal(Regex.Match(ciStep, @"docker run -d --name (\S+)").Groups[1].Value, Regex.Match(ciStep, @"AWID_TEST_CADDY_CONTAINER=(\S+?)""").Groups[1].Value);
        Assert.Equal(Regex.Match(ciStep, @"-p 127\.0\.0\.1:(\d+):443").Groups[1].Value, Regex.Match(ciStep, @"AWID_TEST_CADDY_HTTPS=127\.0\.0\.1:(\d+)""").Groups[1].Value);

        // 4. Every variable the step exports is one the tests read (a misspelled name would silently skip them).
        var testSources = string.Concat(
            File.ReadAllText(RepoFile("Awid.Tests/Runtime/CaddyAdminIntegrationTests.cs")),
            File.ReadAllText(RepoFile("Awid.Tests/Runtime/CaddyCustomDomainIntegrationTests.cs")));
        foreach (var variable in Regex.Matches(ciStep, @"echo ""(AWID_TEST_CADDY_[A-Z]+)=").Select(m => m.Groups[1].Value))
            Assert.Contains($"\"{variable}\"", testSources);

        // 5. The substitutions still match the Caddyfile exactly once each: the step fails (and the tests do not run) when a Caddyfile edit breaks one.
        var caddyfile = File.ReadAllText(RepoFile("deploy-vm/Caddyfile")).Replace("\r\n", "\n");
        var substitutions = Regex.Matches(ciStep, @"\(""(?<old>(?:[^""\\]|\\.)*)"",\s*""(?<new>(?:[^""\\]|\\.)*)""\),")
            .Select(m => m.Groups["old"].Value.Replace("\\n", "\n").Replace("\\t", "\t").Replace("\\\"", "\"").Replace("\\\\", "\\")).ToList();
        Assert.Equal(3, substitutions.Count);
        foreach (var old in substitutions)
            Assert.True(caddyfile.Split(old).Length == 2, $"the CI substitution {old.Replace("\n", "\\n").Replace("\t", "\\t")} does not occur exactly once in deploy-vm/Caddyfile");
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
