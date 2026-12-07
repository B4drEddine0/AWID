using System.Diagnostics;
using System.Text.RegularExpressions;
using Awid.Tests.Deploy;

namespace Awid.Tests.Release;

/// <summary>
/// The <c>awid-infrastructure-setup</c> Claude skill (<c>.claude/skills/awid-infrastructure-setup</c>): its instructions point at files that
/// exist, carry no deployment's identifiers, its custom roles match the runbooks, and its scripts pass their own mock-based suite
/// (fake <c>az</c>, <c>curl</c> and <c>dig</c>: nothing reaches Azure or the network). The vendored <c>impeccable</c> skill stays intact.
/// </summary>
public sealed partial class InfrastructureSkillTests
{
    private static readonly string Root = FindRoot();
    private static readonly string Skill = Path.Combine(Root, ".claude", "skills", "awid-infrastructure-setup");

    private static string FindRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Awid.slnx"))) root = Path.GetDirectoryName(root)!;
        return root;
    }

    private static IEnumerable<string> SkillFiles(params string[] extensions) =>
        Directory.EnumerateFiles(Skill, "*", SearchOption.AllDirectories)
            .Where(f => extensions.Length == 0 || extensions.Contains(Path.GetExtension(f)));

    // Windows checkouts may convert text files to CRLF (core.autocrlf); every pattern below is written for LF.
    private static string Text(string path) => File.ReadAllText(path).Replace("\r\n", "\n");

    private static string Rel(string path) => Path.GetRelativePath(Root, path).Replace('\\', '/');

    [Fact]
    public void Skill_has_the_frontmatter_Claude_needs_to_find_it()
    {
        var text = Text(Path.Combine(Skill, "SKILL.md"));
        var match = Regex.Match(text, @"\A---\r?\n(.*?)\r?\n---", RegexOptions.Singleline);
        Assert.True(match.Success, "SKILL.md must start with YAML frontmatter");
        var front = match.Groups[1].Value;
        Assert.Matches(@"(?m)^name: awid-infrastructure-setup$", front);
        Assert.Matches(@"(?m)^description: "".{100,}""$", front);
        Assert.Matches(@"(?m)^user-invocable: true$", front);
    }

    [Fact]
    public void Every_file_the_skill_refers_to_exists()
    {
        var missing = new List<string>();
        foreach (var file in SkillFiles(".md"))
        {
            var text = Text(file);
            foreach (Match m in BacktickPath().Matches(text))
            {
                var path = m.Groups[1].Value.TrimEnd('.', ',');
                if (path.Contains('<') || path.Contains('*') || IsHostOnly(path)) continue;
                var baseDir = path.StartsWith("docs/") || path.StartsWith("deploy/") || path.StartsWith("deploy-vm/") ? Root : Skill;
                if (!File.Exists(Path.Combine(baseDir, path)) && !Directory.Exists(Path.Combine(baseDir, path)))
                    missing.Add($"{Rel(file)}: {path}");
            }
        }
        Assert.True(missing.Count == 0, "Referenced files that do not exist:\n" + string.Join('\n', missing));
    }

    // Files that exist only on a host, by design (secrets and generated state, all gitignored).
    private static bool IsHostOnly(string path) =>
        path is "deploy/.env" or "deploy-vm/.env" || path.StartsWith("deploy/secrets");

    [Fact]
    public void The_skill_holds_no_real_identifier()
    {
        var problems = new List<string>();
        foreach (var file in SkillFiles())
        {
            var text = Text(file);
            var isTest = Rel(file).Contains("/tests/");
            if (!isTest)
                foreach (Match m in GuidPattern().Matches(text)) problems.Add($"{Rel(file)}: GUID {m.Value}");
            foreach (Match m in Ipv4().Matches(text))
                if (!AllowedAddress(m.Value)) problems.Add($"{Rel(file)}: address {m.Value}");
            foreach (Match m in Email().Matches(text))
                if (!m.Value.EndsWith("@example.com") && !m.Value.EndsWith("@example.test")) problems.Add($"{Rel(file)}: e-mail {m.Value}");
        }
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    // Documentation ranges (RFC 5737), the Docker and VNet ranges the runbooks define, Azure's fixed platform addresses, wildcards.
    private static bool AllowedAddress(string ip) =>
        ip.StartsWith("192.0.2.") || ip.StartsWith("198.51.100.") || ip.StartsWith("203.0.113.")
        || ip.StartsWith("172.17.") || ip.StartsWith("172.30.") || ip.StartsWith("172.31.") || ip.StartsWith("10.20.")
        || ip is "0.0.0.0" or "127.0.0.1" or "169.254.169.254" or "168.63.129.16";

    [Fact]
    public void Scripts_run_in_strict_mode_and_cannot_delete_or_read_credentials()
    {
        foreach (var script in Directory.EnumerateFiles(Path.Combine(Skill, "scripts"), "*.sh"))
        {
            var text = Text(script);
            // planlib.sh is a library that only plan.sh and provision.sh source, after lib.sh (which sets strict mode).
            var isLibrary = Path.GetFileName(script) == "planlib.sh";
            Assert.True(isLibrary || Regex.IsMatch(text, @"(?m)^set -o (errexit -o )?nounset -o pipefail$") || Regex.IsMatch(text, @"(?m)^source .*/lib\.sh""$"),
                $"{Rel(script)} must use strict mode or source lib.sh");
            var code = string.Join('\n', text.Split('\n').Where(l => !l.TrimStart().StartsWith('#')));
            Assert.DoesNotMatch(@"az (group|vm|resource|storage account|acr) delete|create-for-rbac|acr credential|storage account keys|--yes\b", code);
        }
    }

    [Fact]
    public void Custom_role_templates_match_the_runbooks()
    {
        var doc = Text(Path.Combine(Root, "docs", "registry-operations.md"));
        var block = Regex.Match(doc, @"```json\s*\{\s*""Name"": ""AWID Registry Token Issuer"".*?```", RegexOptions.Singleline);
        Assert.True(block.Success, "docs/registry-operations.md no longer has the role definition");
        var documented = Actions(block.Value);
        var template = Actions(Text(Path.Combine(Skill, "templates", "registry-issuer-role.json")));
        Assert.Equal(10, documented.Count);
        Assert.Equal(documented, template);

        var backup = Text(Path.Combine(Skill, "templates", "backup-uploader-role.json"));
        Assert.Contains("\"Microsoft.Storage/storageAccounts/blobServices/containers/blobs/add/action\"", backup);
        Assert.Single(Regex.Matches(backup, @"""Microsoft\.Storage/"));
        Assert.Contains("__ASSIGNABLE_SCOPE__", backup);
    }

    private static SortedSet<string> Actions(string text) =>
        new(Regex.Matches(text, @"""(Microsoft\.ContainerRegistry/[^""]+)""").Select(m => m.Groups[1].Value), StringComparer.Ordinal);

    [Fact]
    public void The_vendored_impeccable_skill_and_its_provenance_are_intact()
    {
        var impeccable = Path.Combine(Root, ".claude", "skills", "impeccable");
        foreach (var name in new[] { "SKILL.md", "LICENSE", "NOTICE.md", "PROVENANCE.md" })
            Assert.True(File.Exists(Path.Combine(impeccable, name)), $"impeccable/{name} is missing");
        Assert.True(Directory.Exists(Path.Combine(impeccable, "reference")));
    }

    [BashFact]
    public void Scripts_have_valid_bash_syntax()
    {
        foreach (var script in Directory.EnumerateFiles(Path.Combine(Skill, "scripts"), "*.sh")
                     .Concat([Path.Combine(Skill, "tests", "run-tests.sh")])
                     .Concat(Directory.EnumerateFiles(Path.Combine(Skill, "tests", "mocks"))))
        {
            var (code, output) = Bash(["-n"], Text(script), Skill);
            Assert.True(code == 0, $"bash -n {Rel(script)}: {output}");
        }
    }

    [BashFact]
    public void The_scripts_pass_their_mock_based_suite()
    {
        var (code, output) = Bash(["run-tests.sh"], null, Path.Combine(Skill, "tests"));
        Assert.True(code == 0 && output.Contains(" 0 failed"), output);
    }

    private static (int Code, string Output) Bash(string[] args, string? stdin, string workingDirectory)
    {
        var psi = new ProcessStartInfo(BashFactAttribute.BashPath!)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        if (stdin is not null) process.StandardInput.Write(stdin.Replace("\r\n", "\n"));
        process.StandardInput.Close();
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(TimeSpan.FromMinutes(5))) { process.Kill(entireProcessTree: true); return (-1, "timed out\n" + stdout); }
        return (process.ExitCode, stdout + stderr.Result);
    }

    [GeneratedRegex(@"`((?:docs|deploy|deploy-vm|scripts|reference|templates|tests)/[A-Za-z0-9_./-]+)`")]
    private static partial Regex BacktickPath();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b")]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();
}
