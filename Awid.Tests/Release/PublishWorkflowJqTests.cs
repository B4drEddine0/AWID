using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Awid.Tests.Release;

/// <summary>
/// Runs the jq programs of .github/workflows/publish-release.yml, taken from the workflow file itself, against
/// GitHub REST API response shapes. jq is on GitHub's runners, where the CI and release jobs fail on any skipped
/// test; elsewhere these tests are skipped unless jq is on the PATH (or AWID_TEST_JQ names it).
/// With -e, jq exits 0 for true and 1 for false; any other code (5: a jq error) is a broken program, never a
/// rejection, so every case below asserts the exact exit code.
/// </summary>
public sealed class PublishWorkflowJqTests
{
    private const string Tag = "v0.1.0";
    private const string Version = "0.1.0";
    private const string Zip = "awid-0.1.0-win-x64.zip";
    private const string RunStarted = "2026-11-04T09:58:12Z";
    private const string RunFinished = "2026-11-04T10:06:40Z";
    private const string Repo = "B4drEddine0/AWID";
    private const string Sha = "b65a35c0efe5ac38958f2056519c7a61e25b6aed";
    private const long WorkflowId = 201234567;

    private static readonly string Workflow = File.ReadAllText(RepoFile(".github/workflows/publish-release.yml")).ReplaceLineEndings("\n");

    // ---- the GitHub Release: exactly the ten uploaded files (5 platforms × archive + checksum) ----

    [JqFact]
    public void Release_files_check_accepts_the_ten_uploaded_files_next_to_the_source_code_links()
    {
        var release = Release();
        Assert.NotNull(release["zipball_url"]);   // what the "Source code" links are: release fields, not assets
        Assert.NotNull(release["tarball_url"]);
        Assert.Equal(0, FilesCheck(release));
    }

    public static TheoryData<string> WrongFiles => ["extra asset", "missing checksum", "missing archive", "other version", "not uploaded yet", "no assets", "source archive uploaded as an asset"];

    [JqTheory]
    [MemberData(nameof(WrongFiles))]
    public void Release_files_check_rejects_anything_but_exactly_the_ten_uploaded_files(string change)
    {
        var release = Release();
        var assets = release["assets"]!.AsArray();
        switch (change)
        {
            case "extra asset": assets.Add(Asset("notes.txt")); break;
            case "missing checksum": assets.RemoveAt(1); break;
            case "missing archive": assets.RemoveAt(0); break;
            case "other version": assets[0]!["name"] = "awid-0.1.1-win-x64.zip"; break;
            case "not uploaded yet": assets[1]!["state"] = "starter"; break;
            case "no assets": assets.Clear(); break;
            case "source archive uploaded as an asset": assets.Add(Asset("AWID-0.1.0.zip")); break;
        }

        Assert.Equal(1, FilesCheck(release));
    }

    // ---- the GitHub Release: published, for this tag, with the right prerelease flag ----

    [JqFact]
    public void Release_flags_check_accepts_a_published_stable_release_for_the_tag() =>
        Assert.Equal(0, Jq(Release(), Program("jq -e --arg tag \"$TAG\" --argjson pre \"$prerelease\""), "-e", "--arg", "tag", Tag, "--argjson", "pre", "false").Exit);

    [JqTheory]
    [InlineData("draft")]
    [InlineData("prerelease")]
    [InlineData("tag")]
    public void Release_flags_check_rejects_drafts_wrong_flags_and_other_tags(string change)
    {
        var release = Release();
        switch (change)
        {
            case "draft": release["draft"] = true; break;
            case "prerelease": release["prerelease"] = true; break;
            case "tag": release["tag_name"] = "v0.1.1"; break;
        }

        Assert.Equal(1, Jq(release, Program("jq -e --arg tag \"$TAG\" --argjson pre \"$prerelease\""), "-e", "--arg", "tag", Tag, "--argjson", "pre", "false").Exit);
    }

    // ---- provenance: uploaded by the upstream run and unchanged since ----

    [JqFact]
    public void Provenance_check_accepts_files_uploaded_by_github_actions_during_the_run() =>
        Assert.Equal(0, ProvenanceCheck(Release()));

    [JqTheory]
    [InlineData("uploaded by a person")]
    [InlineData("uploaded before the run")]
    [InlineData("changed after the run")]
    public void Provenance_check_rejects_files_not_uploaded_by_the_run_or_changed_later(string change)
    {
        var release = Release();
        var checksum = release["assets"]![1]!;
        switch (change)
        {
            case "uploaded by a person": checksum["uploader"]!["login"] = "B4drEddine0"; checksum["uploader"]!["type"] = "User"; break;
            case "uploaded before the run": checksum["created_at"] = "2026-11-04T09:58:11Z"; break;
            case "changed after the run": checksum["updated_at"] = "2026-11-04T10:06:41Z"; break;
        }

        Assert.Equal(1, ProvenanceCheck(release));
    }

    // ---- GitHub's recorded asset digests ----

    [JqFact]
    public void Digest_lookup_returns_the_recorded_digest_or_nothing_for_assets_without_one()
    {
        var program = Program("digest=$(jq -r --arg name \"$name\"");
        var release = Release();
        Assert.Equal("sha256:" + new string('a', 64), Jq(release, program, "-r", "--arg", "name", Zip).Output);
        release["assets"]![0]!.AsObject().Remove("digest");
        var withoutDigest = Jq(release, program, "-r", "--arg", "name", Zip);
        Assert.Equal((0, ""), (withoutDigest.Exit, withoutDigest.Output));
    }

    // ---- the upstream Release run ----

    [JqFact]
    public void Upstream_run_check_accepts_the_successful_tag_push_run_and_reports_its_time_window()
    {
        var run = Jq(Run(), CheckRun, RunArgs("-r"));
        Assert.Equal((0, $"42100000001 {RunStarted} {RunFinished}"), (run.Exit, run.Output));

        // Backfill: the same check over a list of runs picks the matching one.
        var other = Run();
        other["id"] = 42100000000;
        other["head_branch"] = "v0.1.1";
        var list = new JsonObject { ["total_count"] = 2, ["workflow_runs"] = new JsonArray(other, Run()) };
        Assert.Contains("\"[.workflow_runs[] | $check_run][0] // empty\"", Workflow);
        var picked = Jq(list, "[.workflow_runs[] | " + CheckRun + "][0] // empty", RunArgs("-r"));
        Assert.Equal((0, $"42100000001 {RunStarted} {RunFinished}"), (picked.Exit, picked.Output));
    }

    [JqTheory]
    [InlineData("workflow_id", 1L)]
    [InlineData("path", ".github/workflows/ci.yml")]
    [InlineData("event", "workflow_dispatch")]
    [InlineData("status", "in_progress")]
    [InlineData("conclusion", "failure")]
    [InlineData("head_sha", "0000000000000000000000000000000000000000")]
    [InlineData("head_branch", "v0.1.1")]
    [InlineData("repository", "someone/fork")]
    [InlineData("head_repository", "someone/fork")]
    public void Upstream_run_check_rejects_any_other_run(string field, object value)
    {
        var run = Run();
        if (field is "repository" or "head_repository") run[field]!["full_name"] = (string)value;
        else run[field] = value is long number ? JsonValue.Create(number) : JsonValue.Create((string)value);

        var result = Jq(run, CheckRun, RunArgs("-r"));
        Assert.Equal((0, ""), (result.Exit, result.Output));
    }

    // ---- the OIDC token's claims ----

    [JqFact]
    public void Oidc_claims_check_accepts_this_workflow_on_main_only()
    {
        var program = Program("jq -e --arg wf \"$GITHUB_REPOSITORY/.github/workflows/publish-release.yml@refs/heads/main\"");
        string[] args = ["-e", "--arg", "wf", $"{Repo}/.github/workflows/publish-release.yml@refs/heads/main"];
        Assert.Equal(0, Jq(Claims(), program, args).Exit);
        Assert.Equal(0, Jq(Claims("event_name", "workflow_dispatch"), program, args).Exit);
        Assert.Equal(1, Jq(Claims("workflow_ref", $"{Repo}/.github/workflows/ci.yml@refs/heads/main"), program, args).Exit);
        Assert.Equal(1, Jq(Claims("ref", "refs/heads/feature"), program, args).Exit);
        Assert.Equal(1, Jq(Claims("event_name", "push"), program, args).Exit);
    }

    // ---- GitHub API response shapes (REST "Get a release by tag name", "Get a workflow run") ----

    private static JsonObject Release() => new()
    {
        ["url"] = $"https://api.github.com/repos/{Repo}/releases/260000001",
        ["html_url"] = $"https://github.com/{Repo}/releases/tag/{Tag}",
        ["id"] = 260000001,
        ["author"] = new JsonObject { ["login"] = "github-actions[bot]", ["type"] = "Bot" },
        ["tag_name"] = Tag,
        ["target_commitish"] = "main",
        ["name"] = "AWID CLI 0.1.0",
        ["draft"] = false,
        ["immutable"] = false,
        ["prerelease"] = false,
        ["created_at"] = "2026-11-04T09:58:00Z",
        ["published_at"] = "2026-11-04T10:05:30Z",
        ["assets"] = new JsonArray(
            Asset(Zip, size: 31457280), Asset(Zip + ".sha256", size: 89),
            Asset(TarGz("linux-x64"), size: 28311552), Asset(TarGz("linux-x64") + ".sha256", size: 93),
            Asset(TarGz("linux-arm64"), size: 27262976), Asset(TarGz("linux-arm64") + ".sha256", size: 95),
            Asset(TarGz("osx-x64"), size: 29360128), Asset(TarGz("osx-x64") + ".sha256", size: 91),
            Asset(TarGz("osx-arm64"), size: 30408704), Asset(TarGz("osx-arm64") + ".sha256", size: 93)),
        // The "Source code (zip)" and "Source code (tar.gz)" links on the release page.
        ["tarball_url"] = $"https://api.github.com/repos/{Repo}/tarball/{Tag}",
        ["zipball_url"] = $"https://api.github.com/repos/{Repo}/zipball/{Tag}",
        ["body"] = "**Full Changelog**: ...",
    };

    private static string TarGz(string rid) => $"awid-{Version}-{rid}.tar.gz";

    private static JsonObject Asset(string name, long size = 100) => new()
    {
        ["url"] = $"https://api.github.com/repos/{Repo}/releases/assets/1",
        ["id"] = 300000001,
        ["name"] = name,
        ["label"] = "",
        ["uploader"] = new JsonObject { ["login"] = "github-actions[bot]", ["id"] = 41898282, ["type"] = "Bot" },
        ["content_type"] = name.EndsWith(".zip") ? "application/zip" : "application/octet-stream",
        ["state"] = "uploaded",
        ["size"] = size,
        ["digest"] = "sha256:" + new string(name.EndsWith(".zip") ? 'a' : 'b', 64),
        ["download_count"] = 0,
        ["created_at"] = "2026-11-04T10:05:31Z",
        ["updated_at"] = "2026-11-04T10:05:32Z",
        ["browser_download_url"] = $"https://github.com/{Repo}/releases/download/{Tag}/{name}",
    };

    private static JsonObject Run() => new()
    {
        ["id"] = 42100000001,
        ["name"] = "Release",
        ["workflow_id"] = WorkflowId,
        ["path"] = ".github/workflows/release.yml",
        ["event"] = "push",
        ["status"] = "completed",
        ["conclusion"] = "success",
        ["head_branch"] = Tag,
        ["head_sha"] = Sha,
        ["run_attempt"] = 1,
        ["run_started_at"] = RunStarted,
        ["created_at"] = RunStarted,
        ["updated_at"] = RunFinished,
        ["repository"] = new JsonObject { ["full_name"] = Repo },
        ["head_repository"] = new JsonObject { ["full_name"] = Repo },
    };

    private static JsonObject Claims(string? field = null, string? value = null)
    {
        var claims = new JsonObject
        {
            ["iss"] = "https://token.actions.githubusercontent.com",
            ["sub"] = "repo:B4drEddine0@125462180/AWID@1000000001:ref:refs/heads/main",
            ["aud"] = "api://AzureADTokenExchange",
            ["ref"] = "refs/heads/main",
            ["event_name"] = "workflow_run",
            ["workflow_ref"] = $"{Repo}/.github/workflows/publish-release.yml@refs/heads/main",
        };
        if (field is not null) claims[field] = value;
        return claims;
    }

    // ---- running the workflow's own programs ----

    private static int FilesCheck(JsonObject release) =>
        Jq(release, Program("jq -e --arg v \"$version\""), "-e", "--arg", "v", Version).Exit;

    private static int ProvenanceCheck(JsonObject release) =>
        Jq(release, Program("jq -e --arg from \"$run_started\" --arg to \"$run_finished\""), "-e", "--arg", "from", RunStarted, "--arg", "to", RunFinished).Exit;

    private static string CheckRun => Regex.Match(Workflow, @"check_run='([^']*)'").Groups[1].Value is { Length: > 0 } program
        ? program : throw new InvalidOperationException("check_run not found in publish-release.yml");

    private static string[] RunArgs(string mode) => [mode, "--argjson", "wid", WorkflowId.ToString(), "--arg", "sha", Sha, "--arg", "tag", Tag, "--arg", "repo", Repo];

    /// <summary>The single-quoted jq program that follows <paramref name="invocation"/> in the workflow.</summary>
    private static string Program(string invocation)
    {
        var at = Workflow.IndexOf(invocation, StringComparison.Ordinal);
        Assert.True(at >= 0, $"'{invocation}' not found in publish-release.yml");
        Assert.Equal(-1, Workflow.IndexOf(invocation, at + 1, StringComparison.Ordinal));   // exactly one such call
        var match = new Regex(@"\G[^']*'([^']*)'").Match(Workflow, at + invocation.Length);
        Assert.True(match.Success, $"no jq program after '{invocation}'");
        return match.Groups[1].Value;
    }

    private static (int Exit, string Output) Jq(JsonNode input, string program, params string[] options)
    {
        var start = new ProcessStartInfo(JqFactAttribute.JqPath!)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var option in options) start.ArgumentList.Add(option);
        start.ArgumentList.Add(program);
        using var jq = Process.Start(start)!;
        jq.StandardInput.Write(input.ToJsonString());
        jq.StandardInput.Close();
        var output = jq.StandardOutput.ReadToEndAsync();
        var error = jq.StandardError.ReadToEnd();
        jq.WaitForExit();
        Assert.True(jq.ExitCode is 0 or 1, $"jq failed (exit {jq.ExitCode}): {error}");
        return (jq.ExitCode, output.Result.Trim());
    }

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));
}

/// <summary>Runs only when jq is available: AWID_TEST_JQ, or jq on the PATH (always the case on GitHub's runners).</summary>
public sealed class JqFactAttribute : FactAttribute
{
    public static readonly string? JqPath = Find();

    public JqFactAttribute()
    {
        if (JqPath is null) Skip = "jq is not installed; set AWID_TEST_JQ or put jq on the PATH.";
    }

    private static string? Find()
    {
        if (Environment.GetEnvironmentVariable("AWID_TEST_JQ") is { Length: > 0 } configured) return configured;
        var names = OperatingSystem.IsWindows() ? new[] { "jq.exe", "jq-windows-amd64.exe" } : ["jq"];
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(dir => names.Select(name => Path.Combine(dir, name)))
            .FirstOrDefault(File.Exists);
    }
}

/// <summary>A theory that runs only when jq is available (see <see cref="JqFactAttribute"/>).</summary>
public sealed class JqTheoryAttribute : TheoryAttribute
{
    public JqTheoryAttribute()
    {
        if (JqFactAttribute.JqPath is null) Skip = "jq is not installed; set AWID_TEST_JQ or put jq on the PATH.";
    }
}
