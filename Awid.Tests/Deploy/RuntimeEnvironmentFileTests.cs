using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Awid.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Deploy;

/// <summary>
/// M9: the Runtime Manager's unit loads /etc/awid/runtime.env, and what that file carries reaches RuntimeOptions. Two halves are tested:
/// the unit really contains an ACTIVE EnvironmentFile line (it was commented out, so the pinned hashes were never loaded), and the example
/// file, read with systemd's EnvironmentFile syntax and handed to the same configuration pipeline Program.cs uses (environment variables with
/// "__" as the section separator), produces the options a status can be verified against. What this does NOT test is systemd itself reading
/// the file: that is checked on a host with systemd in Stage 2.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class RuntimeEnvironmentFileTests
{
    private static string RepoFile(string relative, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative));

    private static string Read(string relative) => File.ReadAllText(RepoFile(relative)).Replace("\r\n", "\n");

    private static readonly string[] ExpectedNames = ["Runtime__AcrHostname", "Runtime__FirewallExpectedV4Sha256", "Runtime__FirewallExpectedV6Sha256"];

    /// <summary>systemd EnvironmentFile syntax, the subset that matters: comment lines, blank lines, KEY=VALUE (optionally quoted).</summary>
    private static Dictionary<string, string> ParseEnvironmentFile(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            var match = Regex.Match(line, @"^([A-Za-z_][A-Za-z0-9_]*)=(.*)$");
            Assert.True(match.Success, $"not valid EnvironmentFile syntax: {raw}");
            var value = match.Groups[2].Value;
            if (value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'') value = value[1..^1];
            result[match.Groups[1].Value] = value;
        }
        return result;
    }

    // ---- the unit ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_runtime_unit_has_an_active_required_EnvironmentFile_line()
    {
        var lines = Read("deploy-vm/awid-runtime.service").Split('\n');
        var active = lines.Where(l => l.StartsWith("EnvironmentFile=", StringComparison.Ordinal)).ToList();

        Assert.Equal(["EnvironmentFile=/etc/awid/runtime.env"], active);          // exactly one, uncommented, and no leading '-' (a missing file is an error)
        Assert.DoesNotContain(lines, l => Regex.IsMatch(l, @"^\s*#\s*EnvironmentFile=/etc/awid/runtime\.env"));   // not left commented out as well
    }

    [Fact]
    public void The_environment_file_belongs_to_the_service_section()
    {
        var text = Read("deploy-vm/awid-runtime.service");
        Assert.True(text.IndexOf("[Service]", StringComparison.Ordinal) < text.IndexOf("EnvironmentFile=", StringComparison.Ordinal));
        Assert.True(text.IndexOf("EnvironmentFile=", StringComparison.Ordinal) < text.IndexOf("[Install]", StringComparison.Ordinal));
    }

    [Fact]
    public void The_runbook_installs_the_example_to_the_path_the_unit_reads_with_a_restrictive_mode()
    {
        var runbook = Read("docs/deploy-vm-setup.md");
        Assert.Contains("runtime.env.example", runbook);
        Assert.Contains("/etc/awid/runtime.env", runbook);
        Assert.Matches(@"install -m 0640[^\n]*runtime\.env", runbook);
    }

    // ---- the example file --------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_example_file_is_valid_systemd_syntax_carries_exactly_the_expected_variables_and_no_secret()
    {
        var variables = ParseEnvironmentFile(Read("deploy-vm/runtime.env.example"));

        Assert.Equal(ExpectedNames.OrderBy(n => n), variables.Keys.OrderBy(n => n));
        foreach (var (name, value) in variables.Where(v => v.Key != "Runtime__AcrHostname")) Assert.Matches("^[0-9a-f]{64}$", value);   // hashes of public files, not credentials
    }

    [Fact]
    public void The_hashes_in_the_example_are_the_installed_M0_rule_files_hashes()
    {
        var variables = ParseEnvironmentFile(Read("deploy-vm/runtime.env.example"));
        static string Sha(string path) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(RepoFile(path))));

        Assert.Equal(Sha("deploy-vm/firewall/docker-user.v4.rules"), variables["Runtime__FirewallExpectedV4Sha256"]);
        Assert.Equal(Sha("deploy-vm/firewall/docker-user.v6.rules"), variables["Runtime__FirewallExpectedV6Sha256"]);
    }

    // ---- the environment reaches the options, the way Program.cs reads it ----------------------------------------------------------------

    [Fact]
    public async Task The_example_environment_binds_to_RuntimeOptions_and_lets_a_matching_status_verify()
    {
        var variables = ParseEnvironmentFile(Read("deploy-vm/runtime.env.example"));
        var saved = ExpectedNames.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (name, value) in variables) Environment.SetEnvironmentVariable(name, value);

            // The same two lines as Program.cs: the host's configuration (environment variables included) bound to the "Runtime" section.
            var builder = Host.CreateApplicationBuilder([]);
            builder.Services.Configure<RuntimeOptions>(builder.Configuration.GetSection(RuntimeOptions.SectionName));
            using var host = builder.Build();
            var options = host.Services.GetRequiredService<IOptions<RuntimeOptions>>().Value;

            Assert.Equal(variables["Runtime__FirewallExpectedV4Sha256"], options.FirewallExpectedV4Sha256);
            Assert.Equal(variables["Runtime__FirewallExpectedV6Sha256"], options.FirewallExpectedV6Sha256);

            // And with those options a status bound to those hashes is accepted, one bound to anything else is not.
            var dir = Directory.CreateTempSubdirectory("awid-env-").FullName;
            File.WriteAllText(Path.Combine(dir, "boot_id"), "boot-1");
            options.FirewallStatusFile = Path.Combine(dir, "status.json");
            options.BootIdPath = Path.Combine(dir, "boot_id");
            var now = DateTimeOffset.UtcNow;
            string Status(string v4) => JsonSerializer.Serialize(new FirewallStatus
            {
                Schema = 1, Ok = true, GeneratedAt = now, BootId = "boot-1", V4FileSha256 = v4, V6FileSha256 = variables["Runtime__FirewallExpectedV6Sha256"],
                V4ChainSha256 = new string('a', 64), V6ChainSha256 = new string('b', 64), HostInput = true, XtPhysdev = "loaded", BrNetfilter = "loaded", Failures = [],
            });
            var verifier = new FirewallVerifier(Options.Create(options), NullLogger<FirewallVerifier>.Instance, TimeProvider.System);

            File.WriteAllText(options.FirewallStatusFile, Status(variables["Runtime__FirewallExpectedV4Sha256"]));
            Assert.True((await verifier.CheckAsync(default)).Ok);
            File.WriteAllText(options.FirewallStatusFile, Status(new string('9', 64)));
            Assert.False((await verifier.CheckAsync(default)).Ok);
        }
        finally
        {
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public async Task Without_the_environment_file_the_runtime_manager_refuses_every_status_which_is_the_fail_closed_default()
    {
        var saved = ExpectedNames.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var n in ExpectedNames) Environment.SetEnvironmentVariable(n, null);
            var builder = Host.CreateApplicationBuilder([]);
            builder.Services.Configure<RuntimeOptions>(builder.Configuration.GetSection(RuntimeOptions.SectionName));
            using var host = builder.Build();
            var options = host.Services.GetRequiredService<IOptions<RuntimeOptions>>().Value;

            Assert.Equal("", options.FirewallExpectedV4Sha256);
            var verifier = new FirewallVerifier(Options.Create(options), NullLogger<FirewallVerifier>.Instance, TimeProvider.System);
            var result = await verifier.CheckAsync(default);

            Assert.False(result.Ok);
            Assert.Contains("not configured", result.Reason);
        }
        finally
        {
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Theory]
    [InlineData("export Runtime__X=1")]
    [InlineData("Runtime__X = 1")]
    [InlineData("1BAD=2")]
    public void The_parser_rejects_syntax_systemd_would_not_accept(string line)
    {
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => ParseEnvironmentFile(line));
    }
}
