using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Awid.Deploy;
using Microsoft.Extensions.Configuration;

namespace Awid.Tests.Deploy;

/// <summary>Theory version of <see cref="LinuxBashFactAttribute"/>: runs only on Linux with a working bash.</summary>
public sealed class LinuxBashTheoryAttribute : TheoryAttribute
{
    public LinuxBashTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux() || BashFactAttribute.BashPath is null) Skip = "needs Linux and bash; the Linux CI job runs this check.";
    }
}

/// <summary>
/// Packaging and installation of the Runtime Manager and the Deploy API (deploy-vm/package/*, deploy-vm/awid-deploy-api.service, deploy-vm/deploy-api.env.example).
/// Static tests tie the unit, the examples, the scripts and the application code together (paths, credential names, configuration keys). The script tests run the REAL scripts under
/// bash against fake publish outputs and a throw-away AWID_ROOT with stub systemctl/getent/id: they prove what the scripts do and refuse, not what systemd or a real VM does. The one
/// real "dotnet publish" of both services is run by hand in the SDK container (docs/deploy-packaging.md) and is not part of this suite.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class PackagingTests : IDisposable
{
    private readonly string _tmp = Directory.CreateTempSubdirectory("awid-pkg-test-").FullName;

    public void Dispose() { try { Directory.Delete(_tmp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private static string RepoFile(string relative, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative));

    private static string Read(string relative) => File.ReadAllText(RepoFile(relative)).Replace("\r\n", "\n");

    // ---- unit parsing ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>All active (non-comment) "Key=Value" lines of a unit; a key may repeat (LoadCredential, Environment).</summary>
    private static List<(string Key, string Value)> Settings(string unit) =>
        Read(unit).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#') && !l.StartsWith('['))
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2).Select(p => (p[0], p[1])).ToList();

    private static string[] Values(List<(string Key, string Value)> unit, string key) => unit.Where(s => s.Key == key).Select(s => s.Value).ToArray();
    private static string[] Words(List<(string Key, string Value)> unit, string key) => Values(unit, key).SelectMany(v => v.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();

    private const string DeployUnit = "deploy-vm/awid-deploy-api.service";
    private const string RuntimeUnit = "deploy-vm/awid-runtime.service";

    // ---- the Deploy API unit ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_deploy_api_unit_runs_as_its_own_account_without_docker_or_the_caddy_socket()
    {
        var unit = Settings(DeployUnit);

        Assert.Equal("awid-deploy-api", Values(unit, "User").Single());
        Assert.Equal("awid-deploy-api", Values(unit, "Group").Single());
        Assert.Equal(["awid-deploy"], Words(unit, "SupplementaryGroups"));   // only the Runtime Manager socket's group
        Assert.DoesNotContain("docker", Words(unit, "SupplementaryGroups"));
        Assert.DoesNotContain("awid-runtime", Words(unit, "SupplementaryGroups"));
        Assert.Equal("true", Values(unit, "NoNewPrivileges").Single());
        Assert.Empty(Values(unit, "CapabilityBoundingSet").Where(v => v.Length > 0));   // an empty bounding set: no capability at all
        Assert.Contains(unit, s => s is { Key: "CapabilityBoundingSet", Value: "" });
    }

    [Fact]
    public void The_deploy_api_unit_starts_after_the_runtime_manager_and_docker_without_being_bound_to_them()
    {
        var unit = Settings(DeployUnit);

        foreach (var dependency in new[] { "awid-runtime.service", "docker.service" })
            Assert.Contains(dependency, Words(unit, "After"));
        Assert.Contains("awid-runtime.service", Words(unit, "Wants"));
        // A restart of the Runtime Manager or of Docker must not restart or stop the Deploy API.
        foreach (var strong in new[] { "Requires", "BindsTo", "PartOf", "Requisite" })
            Assert.Empty(Words(unit, strong));
        Assert.Equal("simple", Values(unit, "Type").Single());   // the application does not use sd_notify
        Assert.Equal("on-failure", Values(unit, "Restart").Single());
        Assert.Equal("multi-user.target", Values(unit, "WantedBy").Single());
        Assert.Equal("/usr/local/bin/awid-deploy-api", Values(unit, "ExecStart").Single());
        Assert.Equal("/usr/local/bin/awid-deploy-api", Values(unit, "AssertFileIsExecutable").Single());   // a missing binary is a visible failure, not a skipped start
        Assert.Empty(Values(unit, "ConditionPathExists"));
    }

    [Fact]
    public void The_deploy_api_unit_requires_its_environment_file_and_loads_both_secrets_as_credentials()
    {
        var unit = Settings(DeployUnit);

        Assert.Equal("/etc/awid/deploy-api.env", Values(unit, "EnvironmentFile").Single());   // no leading "-": a missing file stops the start
        var credentials = Values(unit, "LoadCredential").ToDictionary(v => v.Split(':', 2)[0], v => v.Split(':', 2)[1]);
        Assert.Equal(["ConnectionStrings__AwidDeploy", "Deploy__DeployCoreServiceSecret"], credentials.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.All(credentials.Values, path => Assert.StartsWith("/etc/awid/credentials/", path));
        Assert.Empty(Values(unit, "SetCredential"));        // a literal value in the unit would be a secret in the repository
        Assert.Empty(Values(unit, "SetCredentialEncrypted"));
        Assert.DoesNotContain(Values(unit, "Environment"), e => Regex.IsMatch(e, "Secret|Password|ConnectionStrings", RegexOptions.IgnoreCase));
    }

    [Fact]
    public void The_deploy_api_unit_sandbox_is_set_and_leaves_out_what_the_dotnet_runtime_needs()
    {
        var unit = Settings(DeployUnit);

        foreach (var key in new[] { "NoNewPrivileges", "PrivateTmp", "PrivateDevices", "ProtectHome", "ProtectKernelTunables", "ProtectKernelModules", "ProtectControlGroups", "RestrictSUIDSGID", "LockPersonality" })
            Assert.Equal("true", Values(unit, key).Single());
        Assert.Equal("strict", Values(unit, "ProtectSystem").Single());
        Assert.Equal("AF_UNIX AF_INET AF_INET6", Values(unit, "RestrictAddressFamilies").Single());   // Unix socket to the Runtime Manager, TCP to PostgreSQL and the Core API
        Assert.Equal("0077", Values(unit, "UMask").Single());
        Assert.Equal(["/var/lib/awid-deploy/keys", "-/var/lib/awid-deploy/sources"], Values(unit, "ReadWritePaths"));   // the one thing it writes: the key ring that protects the tenants' environment variables
        Assert.Empty(Values(unit, "MemoryDenyWriteExecute"));   // the .NET JIT needs writable+executable memory
        Assert.Empty(Values(unit, "SystemCallFilter"));          // not verified against this runtime on a real host
        Assert.Contains("DOTNET_EnableDiagnostics=0", Values(unit, "Environment"));
    }

    [Fact]
    public void The_deploy_api_unit_is_not_a_changed_m0_or_runtime_unit_and_the_runtime_unit_still_matches_the_installer()
    {
        // The Runtime unit is as before: its binary path is the one the installer links.
        Assert.Equal("/usr/local/bin/awid-runtime", Values(Settings(RuntimeUnit), "ExecStart").Single());
        var installer = Read("deploy-vm/package/install-package.sh");
        Assert.Contains("awid-runtime:/opt/awid/current/bin/runtime/awid-runtime", installer);
        Assert.Contains("awid-deploy-api:/opt/awid/current/bin/deploy-api/awid-deploy", installer);
        // The links point at the apphosts the projects produce.
        Assert.Matches(@"<AssemblyName>awid-runtime</AssemblyName>", Read("Awid.Runtime/Awid.Runtime.csproj"));
        Assert.Matches(@"<AssemblyName>awid-deploy</AssemblyName>", Read("Awid.Deploy/Awid.Deploy.csproj"));
        var builder = Read("deploy-vm/package/build-package.sh");
        Assert.Contains("bin/runtime/awid-runtime", builder);
        Assert.Contains("bin/deploy-api/awid-deploy", builder);
    }

    [Fact]
    public void Tmpfiles_keeps_the_deploy_apis_data_owner_only_and_in_its_own_group()
    {
        var entries = Read("deploy-vm/awid-deploy.tmpfiles.conf").Split('\n').Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(p => p[1].StartsWith("/var/lib/awid-deploy", StringComparison.Ordinal)).ToList();

        Assert.Equal(["/var/lib/awid-deploy", "/var/lib/awid-deploy/cert", "/var/lib/awid-deploy/keys", "/var/lib/awid-deploy/sources"], entries.Select(p => p[1]).OrderBy(p => p, StringComparer.Ordinal));
        Assert.All(entries, p => Assert.Equal(["d", p[1], "0700", "awid-deploy-api", "awid-deploy-api"], p.Take(5)));   // owner-only, owner AND group the Deploy API's own: the Runtime Manager's groups are nowhere
        // The unit's account is the one that owns them, with that group as its own, and the Runtime Manager's groups are not named for it.
        var unit = Settings(DeployUnit);
        Assert.Equal("awid-deploy-api", Values(unit, "User").Single());
        Assert.Equal("awid-deploy-api", Values(unit, "Group").Single());
    }

    // ---- configuration: the example, the credentials and the options -------------------------------------------------------------------------------

    private static Dictionary<string, string> ParseEnvFile(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            var m = Regex.Match(line, @"^([A-Za-z_][A-Za-z0-9_]*)=(.*)$");
            Assert.True(m.Success, $"not EnvironmentFile syntax: {raw}");
            result[m.Groups[1].Value] = m.Groups[2].Value;
        }
        return result;
    }

    [Fact]
    public void The_deploy_api_example_holds_only_placeholders_and_none_of_the_secrets()
    {
        var env = ParseEnvFile(Read("deploy-vm/deploy-api.env.example"));

        Assert.Equal(["ASPNETCORE_URLS", "Deploy__AcrHostname", "Deploy__CoreUrl", "Deploy__GatewayDeployServiceTokenSha256"], env.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal("http://172.30.0.1:9090", env["ASPNETCORE_URLS"]);                                   // the decided listener (DeployApiNetworkTests ties it to compose, Caddy and the firewall)
        Assert.All(env.Where(e => e.Key != "ASPNETCORE_URLS").Select(e => e.Value), v => Assert.Contains("REPLACE", v));
        Assert.DoesNotContain("Deploy__DeployCoreServiceSecret", env.Keys);
        Assert.DoesNotContain(env.Keys, k => k.StartsWith("ConnectionStrings", StringComparison.Ordinal));
        Assert.DoesNotMatch(@"(?im)^[^#\n]*password\s*=\s*[^<\s]", Read("deploy-vm/deploy-api.env.example"));
    }

    [Fact]
    public void The_example_keys_are_real_options_and_the_placeholders_fail_the_applications_own_validation()
    {
        var env = ParseEnvFile(Read("deploy-vm/deploy-api.env.example"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(env.Where(e => e.Key.StartsWith("Deploy__", StringComparison.Ordinal)).ToDictionary(e => e.Key.Replace("__", ":"), e => (string?)e.Value)).Build();
        var options = configuration.GetSection(DeployOptions.SectionName).Get<DeployOptions>()!;

        // Every Deploy__ key in the example is a property of DeployOptions (a typo would be silently ignored by the binder, so this is checked here).
        var properties = typeof(DeployOptions).GetProperties().Select(p => p.Name).ToHashSet();
        Assert.All(env.Keys.Where(k => k.StartsWith("Deploy__", StringComparison.Ordinal)), k => Assert.Contains(k["Deploy__".Length..], properties));
        // The placeholder registry host is refused by the same check Program.cs runs on start, so an unedited example cannot start a working service.
        Assert.NotNull(options.AcrHostnameProblem());
        Assert.NotEqual(64, options.GatewayDeployServiceTokenSha256.Length);
    }

    [Fact]
    public void Credential_names_in_the_unit_land_on_the_options_the_application_validates()
    {
        var names = Values(Settings(DeployUnit), "LoadCredential").Select(v => v.Split(':', 2)[0]).ToArray();
        Directory.CreateDirectory(Path.Combine(_tmp, "creds"));
        foreach (var name in names) File.WriteAllText(Path.Combine(_tmp, "creds", name), name.StartsWith("Deploy__", StringComparison.Ordinal) ? "core-secret-value\n" : "Host=db.example.test;Database=awid_deploy;Username=u;Password=p-value\n");

        var configuration = new ConfigurationBuilder().AddSystemdCredentials(Path.Combine(_tmp, "creds")).Build();

        Assert.Equal("core-secret-value", configuration["Deploy:DeployCoreServiceSecret"]);          // the property Program.cs requires, without the trailing line break
        Assert.Equal("Host=db.example.test;Database=awid_deploy;Username=u;Password=p-value", configuration.GetConnectionString(DeployOptions.ConnectionStringName));
        Assert.Equal("core-secret-value", configuration.GetSection("Deploy").Get<DeployOptions>()!.DeployCoreServiceSecret);
    }

    [Fact]
    public void Credentials_win_over_every_other_source_and_a_broken_contract_fails_closed()
    {
        Directory.CreateDirectory(Path.Combine(_tmp, "c2"));
        File.WriteAllText(Path.Combine(_tmp, "c2", "Deploy__DeployCoreServiceSecret"), "from-credential\r\n");
        File.WriteAllText(Path.Combine(_tmp, "c2", ".hidden"), "ignored");
        File.WriteAllText(Path.Combine(_tmp, "c2", "Deploy__AcrHostname"), "kept-as-is  ");   // only the final line break is removed, not other whitespace

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Deploy:DeployCoreServiceSecret"] = "from-environment", ["Deploy:CoreUrl"] = "https://core.example.test" })
            .AddSystemdCredentials(Path.Combine(_tmp, "c2")).Build();

        Assert.Equal("from-credential", configuration["Deploy:DeployCoreServiceSecret"]);
        Assert.Equal("https://core.example.test", configuration["Deploy:CoreUrl"]);
        Assert.Equal("kept-as-is  ", configuration["Deploy:AcrHostname"]);
        Assert.Null(configuration[".hidden"]);
        // No directory from systemd: nothing is added (development, tests). A named directory that does not exist is an error.
        Assert.Null(new ConfigurationBuilder().AddSystemdCredentials(null).AddSystemdCredentials("").Build()["Deploy:DeployCoreServiceSecret"]);
        Assert.Throws<DirectoryNotFoundException>(() => new ConfigurationBuilder().AddSystemdCredentials(Path.Combine(_tmp, "missing")).Build());
    }

    [Fact]
    public void The_application_reads_the_credentials_directory_systemd_provides()
    {
        var program = Read("Awid.Deploy/Program.cs");
        Assert.Matches(@"builder\.Configuration\.AddSystemdCredentials\(Environment\.GetEnvironmentVariable\(""CREDENTIALS_DIRECTORY""\)\)", program);
        Assert.True(program.IndexOf("AddSystemdCredentials", StringComparison.Ordinal) < program.IndexOf("GetConnectionString", StringComparison.Ordinal), "credentials must be loaded before the connection string is read");
    }

    // ---- script text: what the scripts must never do ---------------------------------------------------------------------------------------------

    private static string Code(string relative) => string.Join('\n', Read(relative).Split('\n').Where(l => !l.TrimStart().StartsWith('#')));

    [Fact]
    public void The_build_script_publishes_both_services_self_contained_for_linux_x64_deterministically()
    {
        var code = Code("deploy-vm/package/build-package.sh");

        Assert.Contains("-r linux-x64 --self-contained true", code);
        Assert.Contains("-p:InvariantGlobalization=true", code);
        Assert.Contains("-p:PublishTrimmed=false", code);
        Assert.Contains("-p:ServerGarbageCollector=false", code);
        Assert.Contains("-p:Deterministic=true", code);
        Assert.Contains("-p:ContinuousIntegrationBuild=true", code);
        Assert.Contains("publish Awid.Runtime/Awid.Runtime.csproj", code);
        Assert.Contains("publish Awid.Deploy/Awid.Deploy.csproj", code);
        Assert.Contains("--sort=name", code);
        Assert.Contains("gzip -n", code);
        Assert.DoesNotMatch(@"\b(curl|wget|ssh|scp|rsync|az|docker|systemctl|sudo)\s", code);
    }

    [Fact]
    public void The_installer_never_starts_services_never_reads_a_credential_and_never_touches_the_firewall_or_docker()
    {
        // Lines that only PRINT a suggested command (say "...") are not commands.
        var code = string.Join('\n', Code("deploy-vm/package/install-package.sh").Split('\n').Where(l => !l.TrimStart().StartsWith("say ", StringComparison.Ordinal)));

        Assert.DoesNotMatch(@"\$\{?SYSTEMCTL\}?""?\s+(start|restart|stop|enable|disable|reload|try-restart|mask|unmask|kill)\b", code);
        Assert.DoesNotMatch(@"\bsystemctl\s+(start|restart|stop|enable|disable)\b", code);
        // As a command (at the start of a line or after ; & | or $( ), not as a word in a list such as the group names that are looked up.
        Assert.DoesNotMatch(@"(?m)(^\s*|[;&|]\s*|\$\(\s*)(docker|ufw|iptables|ip6tables|nft|sysctl|curl|wget|ssh|scp|rsync|az|apt|apt-get|dpkg)\s", code);
        Assert.DoesNotMatch(@"\brm\s+-[a-zA-Z]*r[a-zA-Z]*f?\s+(/|""?\$\{?(ROOT|OPT|ETC)\}?""?\s)", code);
        // The credential check looks at owner, mode and size only.
        var function = Regex.Match(code, @"credential_file\(\) \{.*?\n\}", RegexOptions.Singleline).Value;
        Assert.NotEmpty(function);
        Assert.DoesNotMatch(@"\b(cat|head|tail|less|more|xxd|od|strings|base64)\b|(^|[;&|]\s*)read\s|<\s*""?\$\{?f\}?", function);
        Assert.Contains("stat -c %a", function);
        Assert.Contains("[ -s", function);
    }

    [Fact]
    public void The_scripts_have_unix_line_endings_and_the_new_files_are_covered_by_gitattributes()
    {
        foreach (var f in new[] { "build-package.sh", "install-package.sh", "verify-package.sh", "build-in-docker.sh" })
            Assert.DoesNotContain('\r', File.ReadAllText(RepoFile("deploy-vm/package/" + f)));
        Assert.DoesNotContain('\r', File.ReadAllText(RepoFile(DeployUnit)));
        var attributes = File.ReadAllText(RepoFile(".gitattributes"));
        Assert.Matches(@"(?m)^\*\.sh\s+text eol=lf", attributes);
        Assert.Matches(@"(?m)^deploy-vm/\*\.service\s+text eol=lf", attributes);
        Assert.Matches(@"(?m)^deploy-vm/\*\.example\s+text eol=lf", attributes);
        Assert.Contains("artifacts/", File.ReadAllText(RepoFile(".gitignore")));   // package output never enters the repository
    }

    // ---- the real scripts under bash ---------------------------------------------------------------------------------------------------------------

    private const long Epoch = 1_700_000_000;

    private (int Exit, string Output) Bash(string script, string[] args, Dictionary<string, string>? env = null, string? stdin = null)
    {
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(script);
        foreach (var a in args) start.ArgumentList.Add(a);
        foreach (var (k, v) in env ?? []) start.Environment[k] = v;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(120_000), $"{Path.GetFileName(script)} did not finish");
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    private static void WriteFile(string path, string content, UnixFileMode? mode = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (mode is { } m) File.SetUnixFileMode(path, m);
    }

    private const UnixFileMode Exec = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    /// <summary>A stand-in for the output of "dotnet publish --self-contained": the files verify-package.sh requires of a self-contained build.</summary>
    private string FakePublish(string name, string entry, bool deploy)
    {
        var dir = Path.Combine(_tmp, "publish-" + name);
        WriteFile(Path.Combine(dir, entry), "#!/bin/sh\necho " + entry + "\n", Exec);
        WriteFile(Path.Combine(dir, entry + ".dll"), "managed " + entry);
        WriteFile(Path.Combine(dir, entry + ".deps.json"), "{}");
        WriteFile(Path.Combine(dir, entry + ".runtimeconfig.json"), "{\n  \"runtimeOptions\": {\n    \"includedFrameworks\": [ { \"name\": \"Microsoft.AspNetCore.App\" } ],\n    \"configProperties\": {\n      \"System.Globalization.Invariant\": true\n    }\n  }\n}\n");
        foreach (var f in new[] { "libcoreclr.so", "libhostfxr.so", "libhostpolicy.so", "System.Private.CoreLib.dll" }) WriteFile(Path.Combine(dir, f), "native " + f, Exec);
        if (deploy) WriteFile(Path.Combine(dir, "awid-runtime.dll"), "managed runtime library");
        return dir;
    }

    private string BuildPackage(string version = "1.2.3", string? outDir = null, bool expectSuccess = true)
    {
        var @out = outDir ?? Path.Combine(_tmp, "out-" + version);
        var (exit, output) = Bash(RepoFile("deploy-vm/package/build-package.sh"),
            ["--version", version, "--out", @out, "--source-date-epoch", Epoch.ToString(), "--prebuilt-runtime", FakePublish("runtime", "awid-runtime", false), "--prebuilt-deploy", FakePublish("deploy", "awid-deploy", true)]);
        if (expectSuccess) Assert.True(exit == 0, output);
        return Path.Combine(@out, $"awid-deploy-{version}-linux-x64");
    }

    private (int Exit, string Output) Verify(string target) => Bash(RepoFile("deploy-vm/package/verify-package.sh"), [target]);

    private static string[] FilesIn(string dir) => Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/')).OrderBy(f => f, StringComparer.Ordinal).ToArray();

    private static void Resum(string dir)
    {
        var lines = FilesIn(dir).Where(f => f != "SHA256SUMS").Select(f => $"{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(dir, f))))}  {f}");
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), string.Join('\n', lines) + "\n");
    }

    [LinuxBashFact]
    public void A_package_has_exactly_the_documented_contents_and_a_manifest_that_matches()
    {
        var dir = BuildPackage();

        Assert.Equal(
            new[]
            {
                "SHA256SUMS", "manifest.json",
                "bin/deploy-api/System.Private.CoreLib.dll", "bin/deploy-api/awid-deploy", "bin/deploy-api/awid-deploy.deps.json", "bin/deploy-api/awid-deploy.dll",
                "bin/deploy-api/awid-deploy.runtimeconfig.json", "bin/deploy-api/awid-runtime.dll", "bin/deploy-api/libcoreclr.so", "bin/deploy-api/libhostfxr.so", "bin/deploy-api/libhostpolicy.so",
                "bin/runtime/System.Private.CoreLib.dll", "bin/runtime/awid-runtime", "bin/runtime/awid-runtime.deps.json", "bin/runtime/awid-runtime.dll",
                "bin/runtime/awid-runtime.runtimeconfig.json", "bin/runtime/libcoreclr.so", "bin/runtime/libhostfxr.so", "bin/runtime/libhostpolicy.so",
                "config/deploy-api.env.example", "config/runtime.env.example",
                "install/install-package.sh", "install/verify-package.sh",
                "systemd/awid-deploy-api.service", "systemd/awid-deploy.tmpfiles.conf", "systemd/awid-runtime.service",
            }.OrderBy(f => f, StringComparer.Ordinal),
            FilesIn(dir));
        var manifest = File.ReadAllText(Path.Combine(dir, "manifest.json"));
        Assert.Contains("\"version\": \"1.2.3\"", manifest);
        Assert.Contains("\"runtimeIdentifier\": \"linux-x64\"", manifest);
        Assert.Contains("\"selfContained\": true", manifest);
        Assert.Contains("\"runtimeEntrypoint\": \"bin/runtime/awid-runtime\"", manifest);
        Assert.Contains("\"deployApiEntrypoint\": \"bin/deploy-api/awid-deploy\"", manifest);
        Assert.Contains($"\"sourceDateEpoch\": \"{Epoch}\"", manifest);
        // The packaged files ARE the repository's files.
        Assert.Equal(Read(DeployUnit), File.ReadAllText(Path.Combine(dir, "systemd/awid-deploy-api.service")).Replace("\r\n", "\n"));
        Assert.Equal(Read(RuntimeUnit), File.ReadAllText(Path.Combine(dir, "systemd/awid-runtime.service")).Replace("\r\n", "\n"));
        Assert.Equal(Read("deploy-vm/runtime.env.example"), File.ReadAllText(Path.Combine(dir, "config/runtime.env.example")).Replace("\r\n", "\n"));
        Assert.True(File.GetUnixFileMode(Path.Combine(dir, "bin/runtime/awid-runtime")).HasFlag(UnixFileMode.UserExecute));
        Assert.True(File.GetUnixFileMode(Path.Combine(dir, "install/install-package.sh")).HasFlag(UnixFileMode.UserExecute));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(Epoch), new DateTimeOffset(File.GetLastWriteTimeUtc(Path.Combine(dir, "bin/runtime/awid-runtime"))));
        Assert.True(File.Exists(dir + ".tar.gz"));
        Assert.True(File.Exists(dir + ".tar.gz.sha256"));
        Assert.Equal(0, Verify(dir).Exit);
        Assert.Equal(0, Verify(dir + ".tar.gz").Exit);   // the tarball verifies too, including its .sha256
    }

    [LinuxBashFact]
    public void The_same_inputs_give_byte_identical_tarballs()
    {
        BuildPackage(outDir: Path.Combine(_tmp, "a"));
        BuildPackage(outDir: Path.Combine(_tmp, "b"));

        Assert.Equal(File.ReadAllBytes(Path.Combine(_tmp, "a/awid-deploy-1.2.3-linux-x64.tar.gz")), File.ReadAllBytes(Path.Combine(_tmp, "b/awid-deploy-1.2.3-linux-x64.tar.gz")));
        Assert.Equal(File.ReadAllText(Path.Combine(_tmp, "a/awid-deploy-1.2.3-linux-x64.tar.gz.sha256")), File.ReadAllText(Path.Combine(_tmp, "b/awid-deploy-1.2.3-linux-x64.tar.gz.sha256")));
    }

    [LinuxBashFact]
    public void The_manifest_records_the_commit_and_whether_the_tree_was_dirty_when_the_wrapper_says_so()
    {
        var (exit, output) = Bash(RepoFile("deploy-vm/package/build-package.sh"),
            ["--version", "1.0.0", "--out", Path.Combine(_tmp, "dirty"), "--source-date-epoch", "1", "--prebuilt-runtime", FakePublish("runtime", "awid-runtime", false), "--prebuilt-deploy", FakePublish("deploy", "awid-deploy", true)],
            new() { ["AWID_PACKAGE_GIT_COMMIT"] = new string('a', 40), ["AWID_PACKAGE_GIT_DIRTY"] = "true" });

        Assert.True(exit == 0, output);
        var manifest = File.ReadAllText(Path.Combine(_tmp, "dirty", "awid-deploy-1.0.0-linux-x64", "manifest.json"));
        Assert.Contains($"\"gitCommit\": \"{new string('a', 40)}\"", manifest);
        Assert.Contains("\"gitWorkingTreeDirty\": \"true\"", manifest);
    }

    [LinuxBashFact]
    public void The_builder_refuses_a_missing_or_malformed_version_and_incomplete_prebuilt_input()
    {
        var script = RepoFile("deploy-vm/package/build-package.sh");
        // (Without --version the builder takes deploy-vm/package/VERSION: DeployApiNetworkTests covers that, with prebuilt input so that nothing is published.)
        Assert.NotEqual(0, Bash(script, ["--version", "latest", "--out", Path.Combine(_tmp, "o2"), "--source-date-epoch", "1"]).Exit);
        Assert.NotEqual(0, Bash(script, ["--version", "1.0.0", "--out", Path.Combine(_tmp, "o3"), "--source-date-epoch", "1", "--prebuilt-runtime", FakePublish("runtime", "awid-runtime", false)]).Exit);
        Assert.NotEqual(0, Bash(script, ["--version", "1.0.0", "--out", Path.Combine(_tmp, "o4"), "--source-date-epoch", "soon"]).Exit);
        Assert.False(Directory.Exists(Path.Combine(_tmp, "o1", "awid-deploy-1.0.0-linux-x64.tar.gz")));
    }

    [LinuxBashFact]
    public void The_builder_does_not_package_a_build_that_fails_verification()
    {
        // A framework-dependent build (no includedFrameworks) must stop the build, not produce a tarball that cannot start on a VM without .NET.
        var broken = FakePublish("broken", "awid-runtime", false);
        File.WriteAllText(Path.Combine(broken, "awid-runtime.runtimeconfig.json"), "{ \"runtimeOptions\": { \"framework\": { \"name\": \"Microsoft.AspNetCore.App\" } } }");

        var (exit, output) = Bash(RepoFile("deploy-vm/package/build-package.sh"),
            ["--version", "1.0.0", "--out", Path.Combine(_tmp, "o5"), "--source-date-epoch", "1", "--prebuilt-runtime", broken, "--prebuilt-deploy", FakePublish("deploy", "awid-deploy", true)]);

        Assert.NotEqual(0, exit);
        Assert.Contains("includedFrameworks", output);
        Assert.False(File.Exists(Path.Combine(_tmp, "o5", "awid-deploy-1.0.0-linux-x64.tar.gz")));
    }

    public static TheoryData<string> Defects => new() { "missing-entrypoint", "altered-file", "extra-file", "not-executable", "framework-dependent", "no-invariant", "private-key", "pfx", "password", "env-file", "symlink", "unit-without-credential", "version-mismatch", "missing-install-script" };

    [LinuxBashTheory]
    [MemberData(nameof(Defects))]
    public void The_verifier_catches(string defect)
    {
        var dir = BuildPackage();
        var runtimeConfig = Path.Combine(dir, "bin/runtime/awid-runtime.runtimeconfig.json");
        var resum = true;
        switch (defect)
        {
            case "missing-entrypoint": File.Delete(Path.Combine(dir, "bin/deploy-api/awid-deploy")); resum = false; break;
            case "altered-file": File.AppendAllText(Path.Combine(dir, "bin/runtime/awid-runtime.dll"), "x"); resum = false; break;
            case "extra-file": File.WriteAllText(Path.Combine(dir, "bin/runtime/planted.dll"), "x"); resum = false; break;
            case "not-executable": File.SetUnixFileMode(Path.Combine(dir, "bin/runtime/awid-runtime"), UnixFileMode.UserRead | UnixFileMode.UserWrite); break;
            case "framework-dependent": File.WriteAllText(runtimeConfig, "{ \"runtimeOptions\": { \"configProperties\": { \"System.Globalization.Invariant\": true } } }"); break;
            case "no-invariant": File.WriteAllText(runtimeConfig, "{ \"runtimeOptions\": { \"includedFrameworks\": [] } }"); break;
            case "private-key": File.AppendAllText(Path.Combine(dir, "config/runtime.env.example"), "\n# -----BEGIN RSA PRIVATE KEY-----\n"); break;
            case "pfx": File.WriteAllText(Path.Combine(dir, "config/deploy-dp.pfx"), "x"); break;
            case "password": File.AppendAllText(Path.Combine(dir, "config/deploy-api.env.example"), "\nDeploy__Something=Host=db;Password=hunter2hunter2\n"); break;
            case "env-file": File.WriteAllText(Path.Combine(dir, "config/.env"), "A=B"); break;
            case "symlink": File.CreateSymbolicLink(Path.Combine(dir, "config/link"), "/etc/passwd"); break;
            case "unit-without-credential":
                var unit = Path.Combine(dir, "systemd/awid-deploy-api.service");
                File.WriteAllText(unit, string.Join('\n', File.ReadAllLines(unit).Where(l => !l.StartsWith("LoadCredential=ConnectionStrings__AwidDeploy", StringComparison.Ordinal))) + "\n"); break;
            case "version-mismatch": File.WriteAllText(Path.Combine(dir, "manifest.json"), File.ReadAllText(Path.Combine(dir, "manifest.json")).Replace("\"version\": \"1.2.3\"", "\"version\": \"9.9.9\"")); break;
            case "missing-install-script": File.Delete(Path.Combine(dir, "install/install-package.sh")); resum = false; break;
        }
        if (resum && defect != "symlink") Resum(dir);   // the defect is in what was built, not in a stale checksum list

        var (exit, output) = Verify(dir);

        Assert.Equal(1, exit);
        Assert.Contains("PACKAGE NOT OK", output);
    }

    [LinuxBashFact]
    public void A_tarball_that_does_not_match_its_sha256_is_refused()
    {
        var dir = BuildPackage();
        File.WriteAllText(dir + ".tar.gz.sha256", new string('0', 64) + "  " + Path.GetFileName(dir) + ".tar.gz\n");

        var (exit, output) = Verify(dir + ".tar.gz");

        Assert.Equal(1, exit);
        Assert.Contains("does not match", output);
    }

    // ---- install, check, activate, rollback ---------------------------------------------------------------------------------------------------------

    private string Root => Path.Combine(_tmp, "root");

    private Dictionary<string, string> InstallEnv()
    {
        var bin = Path.Combine(_tmp, "stubs");
        Directory.CreateDirectory(bin);
        WriteFile(Path.Combine(bin, "systemctl"), "#!/usr/bin/env bash\necho \"$*\" >> \"$STUB_LOG\"\n", Exec);
        // getent passwd|group <name>: known when listed in FAKE_USERS / FAKE_GROUPS (space separated).
        WriteFile(Path.Combine(bin, "getent"), "#!/usr/bin/env bash\ncase \"$1\" in passwd) list=\"$FAKE_USERS\" ;; group) list=\"$FAKE_GROUPS\" ;; *) exit 2 ;; esac\nfor n in $list; do [ \"$n\" = \"$2\" ] && exit 0; done\nexit 2\n", Exec);
        // id -nG <user>: all groups, from FAKE_MEMBERS_<user with - as _>; id -gn <user>: the primary group, from FAKE_PRIMARY_<user with - as _>.
        WriteFile(Path.Combine(bin, "id"), "#!/usr/bin/env bash\nif [ \"$1\" = \"-gn\" ]; then var=\"FAKE_PRIMARY_${2//-/_}\"; else var=\"FAKE_MEMBERS_${2//-/_}\"; fi\necho \"${!var}\"\n", Exec);
        // stat: the real one, except that the owner and group of the data directories (%U / %G) come from FAKE_DATA_OWNER / FAKE_DATA_GROUP (a test cannot chown to another account).
        WriteFile(Path.Combine(bin, "stat"), "#!/usr/bin/env bash\ncase \"$2\" in %U) echo \"${FAKE_DATA_OWNER:-awid-deploy-api}\" ;; %G) echo \"${FAKE_DATA_GROUP:-awid-deploy-api}\" ;; *) exec /usr/bin/env stat \"$@\" ;; esac\n", Exec);
        return new()
        {
            ["AWID_STAT"] = Path.Combine(bin, "stat"),
            ["AWID_ROOT"] = Root, ["AWID_ALLOW_NONROOT"] = "1", ["STUB_LOG"] = Path.Combine(_tmp, "systemctl.log"),
            ["AWID_SYSTEMCTL"] = Path.Combine(bin, "systemctl"), ["AWID_GETENT"] = Path.Combine(bin, "getent"), ["AWID_ID"] = Path.Combine(bin, "id"),
            ["FAKE_USERS"] = "awid-runtime awid-deploy-api", ["FAKE_GROUPS"] = "docker awid-deploy awid-runtime awid-deploy-api",
            ["FAKE_MEMBERS_awid_runtime"] = "awid-runtime docker awid-deploy", ["FAKE_MEMBERS_awid_deploy_api"] = "awid-deploy-api awid-deploy",
            ["FAKE_PRIMARY_awid_runtime"] = "awid-runtime", ["FAKE_PRIMARY_awid_deploy_api"] = "awid-deploy-api",
        };
    }

    private (int Exit, string Output) Installer(string package, string[] args, Dictionary<string, string>? env = null) =>
        Bash(Path.Combine(package, "install/install-package.sh"), args, env ?? InstallEnv());

    private static void Ok((int Exit, string Output) result) => Assert.True(result.Exit == 0, result.Output);

    private string R(string path) => Path.Combine(Root, path);

    private string SystemctlLog => File.Exists(Path.Combine(_tmp, "systemctl.log")) ? File.ReadAllText(Path.Combine(_tmp, "systemctl.log")) : "";

    [LinuxBashFact]
    public void Stage_copies_a_verified_release_installs_what_is_absent_and_creates_no_live_configuration_and_starts_nothing()
    {
        var dir = BuildPackage();

        var (exit, output) = Installer(dir, ["stage", dir]);

        Assert.True(exit == 0, output);
        Assert.True(File.Exists(R("opt/awid/releases/1.2.3/bin/runtime/awid-runtime")));
        Assert.Equal(0, Verify(R("opt/awid/releases/1.2.3")).Exit);
        Assert.True(File.Exists(R("etc/systemd/system/awid-deploy-api.service")));
        Assert.True(File.Exists(R("etc/systemd/system/awid-runtime.service")));
        Assert.True(File.Exists(R("etc/tmpfiles.d/awid-deploy.conf")));
        Assert.True(File.Exists(R("etc/awid/runtime.env.example")));
        Assert.True(File.Exists(R("etc/awid/deploy-api.env.example")));
        // What is never created: live configuration, credentials, links, an active release.
        Assert.False(File.Exists(R("etc/awid/runtime.env")));
        Assert.False(File.Exists(R("etc/awid/deploy-api.env")));
        Assert.Empty(Directory.GetFiles(R("etc/awid/credentials")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(R("etc/awid/credentials")));
        Assert.False(Directory.Exists(R("usr/local/bin")));
        Assert.False(File.Exists(R("opt/awid/current")) || Directory.Exists(R("opt/awid/current")));
        Assert.Equal("daemon-reload", SystemctlLog.Trim());                          // the only systemctl call: no start, restart, enable
        Assert.Empty(Directory.GetFileSystemEntries(R("opt/awid/releases"), ".*"));   // no staging leftovers
    }

    [LinuxBashFact]
    public void Stage_is_repeatable_and_never_overwrites_a_release_with_different_content()
    {
        var dir = BuildPackage();
        Ok(Installer(dir, ["stage", dir]));
        File.WriteAllText(Path.Combine(_tmp, "systemctl.log"), "");

        var again = Installer(dir, ["stage", dir]);
        Assert.Equal(0, again.Exit);
        Assert.Contains("already staged with identical content", again.Output);
        Assert.Equal("", SystemctlLog);                                             // nothing changed, nothing reloaded

        // Same version, different bytes (a rebuilt binary that was not given a new version).
        var other = BuildPackage(outDir: Path.Combine(_tmp, "other"));
        File.AppendAllText(Path.Combine(other, "bin/runtime/awid-runtime.dll"), "changed");
        Resum(other);
        File.WriteAllText(Path.Combine(other, "manifest.json"), File.ReadAllText(Path.Combine(other, "manifest.json")));
        Resum(other);
        var refused = Installer(other, ["stage", other]);
        Assert.NotEqual(0, refused.Exit);
        Assert.Contains("DIFFERENT content", refused.Output);
        Assert.DoesNotContain("changed", File.ReadAllText(R("opt/awid/releases/1.2.3/bin/runtime/awid-runtime.dll")));
    }

    [LinuxBashFact]
    public void Stage_refuses_a_corrupt_package_before_it_touches_the_host()
    {
        var dir = BuildPackage();
        File.AppendAllText(Path.Combine(dir, "bin/deploy-api/awid-deploy.dll"), "x");

        var (exit, output) = Installer(dir, ["stage", dir]);

        Assert.NotEqual(0, exit);
        Assert.Contains("not valid", output);
        Assert.False(Directory.Exists(R("opt")));
        Assert.False(Directory.Exists(R("etc")));
        Assert.Equal("", SystemctlLog);
    }

    [LinuxBashFact]
    public void A_unit_that_differs_from_the_package_is_not_overwritten_unless_asked_and_then_a_backup_is_kept()
    {
        var dir = BuildPackage();
        WriteFile(R("etc/systemd/system/awid-runtime.service"), "[Service]\n# local edit of the operator\nExecStart=/usr/local/bin/awid-runtime\n");

        var (exit, output) = Installer(dir, ["stage", dir]);

        Assert.Equal(3, exit);                                                      // staged, but a human must decide
        Assert.Contains("DIFFERS", output);
        Assert.Contains("local edit of the operator", File.ReadAllText(R("etc/systemd/system/awid-runtime.service")));
        Assert.Equal(Read(RuntimeUnit), File.ReadAllText(R("etc/systemd/system/awid-runtime.service.new")).Replace("\r\n", "\n"));
        Assert.True(Directory.Exists(R("opt/awid/releases/1.2.3")));                // the release itself is staged

        var (exit2, output2) = Installer(dir, ["stage", dir, "--replace-units"]);

        Assert.True(exit2 == 0, output2);
        Assert.Equal(Read(RuntimeUnit), File.ReadAllText(R("etc/systemd/system/awid-runtime.service")).Replace("\r\n", "\n"));
        var backup = Assert.Single(Directory.GetFiles(R("etc/systemd/system"), "awid-runtime.service.bak-*"));
        Assert.Contains("local edit of the operator", File.ReadAllText(backup));
    }

    [LinuxBashFact]
    public void Activate_links_the_binaries_switches_atomically_keeps_the_previous_release_and_rolls_back()
    {
        var one = BuildPackage("1.0.0"); var two = BuildPackage("1.1.0");
        Ok(Installer(one, ["stage", one]));
        Ok(Installer(two, ["stage", two]));

        var first = Installer(one, ["activate", "1.0.0"]);
        Assert.True(first.Exit == 0, first.Output);
        Assert.Equal("/opt/awid/current/bin/runtime/awid-runtime", new FileInfo(R("usr/local/bin/awid-runtime")).LinkTarget);
        Assert.Equal("/opt/awid/current/bin/deploy-api/awid-deploy", new FileInfo(R("usr/local/bin/awid-deploy-api")).LinkTarget);
        Assert.Equal("releases/1.0.0", new FileInfo(R("opt/awid/current")).LinkTarget);
        Assert.False(new FileInfo(R("opt/awid/previous")).Exists || Directory.Exists(R("opt/awid/previous")));
        Assert.Contains("NOT restarted", first.Output);
        Assert.DoesNotContain("restart", SystemctlLog);                              // it only prints the commands

        Ok(Installer(two, ["activate", "1.1.0"]));
        Assert.Equal("releases/1.1.0", new FileInfo(R("opt/awid/current")).LinkTarget);
        Assert.Equal("releases/1.0.0", new FileInfo(R("opt/awid/previous")).LinkTarget);
        Assert.Empty(Directory.GetFileSystemEntries(R("opt/awid"), "*.new.*"));      // no temporary link left behind
        Assert.Contains("already active", Installer(two, ["activate", "1.1.0"]).Output);

        var back = Installer(two, ["rollback"]);
        Assert.True(back.Exit == 0, back.Output);
        Assert.Equal("releases/1.0.0", new FileInfo(R("opt/awid/current")).LinkTarget);
        Assert.Equal("releases/1.1.0", new FileInfo(R("opt/awid/previous")).LinkTarget);   // a second rollback goes forward again
        Assert.Contains("NOT rolled back", back.Output);                                   // units and configuration are not part of a rollback
    }

    [LinuxBashFact]
    public void Activate_and_rollback_refuse_what_they_cannot_vouch_for()
    {
        var one = BuildPackage("1.0.0"); var two = BuildPackage("1.1.0");
        Ok(Installer(one, ["stage", one]));

        Assert.NotEqual(0, Installer(one, ["activate", "9.9.9"]).Exit);              // not staged
        var noPrevious = Installer(one, ["rollback"]);                               // nothing to go back to
        Assert.NotEqual(0, noPrevious.Exit);
        Assert.Contains("no previous release", noPrevious.Output);

        File.AppendAllText(R("opt/awid/releases/1.0.0/bin/runtime/awid-runtime.dll"), "tamper");
        var (exit, output) = Installer(one, ["activate", "1.0.0"]);
        Assert.NotEqual(0, exit);
        Assert.Contains("no longer verifies", output);
        Assert.False(File.Exists(R("usr/local/bin/awid-runtime")) || new FileInfo(R("usr/local/bin/awid-runtime")).LinkTarget is not null);

        // A file that is not our link is never overwritten.
        Ok(Installer(two, ["stage", two]));
        WriteFile(R("usr/local/bin/awid-runtime"), "#!/bin/sh\n# something else\n");
        var conflict = Installer(two, ["activate", "1.1.0"]);
        Assert.NotEqual(0, conflict.Exit);
        Assert.Contains("is not overwritten", conflict.Output);
        Assert.Contains("something else", File.ReadAllText(R("usr/local/bin/awid-runtime")));
        Assert.False(File.Exists(R("opt/awid/current")) || Directory.Exists(R("opt/awid/current")));   // and it did not half-switch
    }

    // ---- check: is the host ready to START the services -----------------------------------------------------------------------------------------

    private const string Sentinel = "SENTINEL-SECRET-VALUE-0123456789";

    private static string Hex(char c) => new(c, 64);

    private Dictionary<string, string> ReadyHost()
    {
        var dir = BuildPackage();
        var env = InstallEnv();
        Ok(Installer(dir, ["stage", dir], env));
        Ok(Installer(dir, ["activate", "1.2.3"], env));
        WriteFile(R("etc/awid/runtime.env"), string.Join('\n',
            $"Runtime__FirewallExpectedV4Sha256={Hex('a')}", $"Runtime__FirewallExpectedV6Sha256={Hex('b')}", "Runtime__AcrHostname=registry.example.test",
            $"Runtime__QuotaTestImage=docker.io/library/busybox@sha256:{Hex('c')}",
            "Runtime__Capacity__MaxTenants=10", "Runtime__Capacity__MaxTotalMemoryMb=8192", "Runtime__Capacity__MaxTotalCpuCores=4", "Runtime__Capacity__MaxTotalDiskMb=40960",
            "Runtime__Capacity__MaxImageSizeMb=1024", "Runtime__Capacity__MaxTotalImageStorageMb=10240") + "\n", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        WriteFile(R("etc/awid/deploy-api.env"), string.Join('\n',
            "ASPNETCORE_URLS=http://10.9.8.7:9090", "Deploy__CoreUrl=https://core.example.test", $"Deploy__GatewayDeployServiceTokenSha256={Hex('d')}", "Deploy__AcrHostname=registry.example.test", "Deploy__PublicRegistryHost=registry.core.example.test") + "\n",
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        foreach (var credential in new[] { "etc/awid/acr-credential", "etc/awid/credentials/deploy-core-service-secret", "etc/awid/credentials/deploy-db-connection-string" })
            WriteFile(R(credential), Sentinel + "\n", UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Directory.CreateDirectory(R("run/awid-runtime"));
        foreach (var data in new[] { "var/lib/awid-deploy", "var/lib/awid-deploy/keys", "var/lib/awid-deploy/cert" })
        {
            Directory.CreateDirectory(R(data));
            File.SetUnixFileMode(R(data), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return env;
    }

    private (int Exit, string Output) Check(Dictionary<string, string> env, params string[] extra) => Installer(Path.Combine(Root, "opt/awid/current"), ["check", .. extra], env);

    [LinuxBashFact]
    public void A_fully_prepared_host_passes_the_check_and_no_secret_value_is_ever_printed()
    {
        var env = ReadyHost();

        var (exit, output) = Check(env);

        Assert.True(exit == 0, output);
        Assert.Contains("CHECK PASSED", output);
        Assert.DoesNotContain(Sentinel, output);
        Assert.Contains("content not read", output);
        Assert.DoesNotContain("10.9.8.7", output);                                 // not even non-secret values are echoed: only key names and verdicts
        Assert.DoesNotContain("registry.example.test", output);
    }

    [LinuxBashFact]
    public void A_host_with_nothing_prepared_fails_the_check_with_every_missing_piece_named()
    {
        var dir = BuildPackage();
        var env = InstallEnv();
        Ok(Installer(dir, ["stage", dir], env));   // staged only: not activated, no configuration, no credentials

        var (exit, output) = Installer(dir, ["check", "--release", "1.2.3"], env);

        Assert.Equal(1, exit);
        Assert.Contains("CHECK FAILED", output);
        foreach (var expected in new[] { "runtime.env", "deploy-api.env", "deploy-core-service-secret", "deploy-db-connection-string", "acr-credential", "/run/awid-runtime", "/usr/local/bin/awid-runtime", "/usr/local/bin/awid-deploy-api", "no active release" })
            Assert.Contains(expected, output);
    }

    public static TheoryData<string, string> HostDefects => new()
    {
        { "placeholder-listen-address", "ASPNETCORE_URLS" }, { "wildcard-listen-address", "listens on every address" }, { "ipv6-wildcard", "listens on every address" },
        { "core-url-trailing-slash", "must not end with" }, { "core-url-http", "https://" }, { "core-secret-in-env", "Deploy__DeployCoreServiceSecret is in deploy-api.env" },
        { "connection-string-in-env", "ConnectionStrings__AwidDeploy is in deploy-api.env" }, { "acr-mismatch", "differs from Runtime__AcrHostname" }, { "bad-token-hash", "Deploy__GatewayDeployServiceTokenSha256" },
        { "env-world-readable", "mode 644" }, { "credential-group-readable", "mode 640" }, { "credential-empty", "is empty" }, { "credential-missing", "does not exist" },
        { "quota-image-by-tag", "Runtime__QuotaTestImage" }, { "testing-mode", "TestingUnlimited" }, { "capacity-missing", "MaxTotalImageStorageMb" }, { "capacity-zero", "MaxTenants" },
        { "bad-firewall-hash", "Runtime__FirewallExpectedV4Sha256" }, { "deploy-api-in-docker", "must not be" }, { "runtime-not-in-docker", "not in the docker group" },
        { "no-deploy-user", "user awid-deploy-api does not exist" }, { "no-socket-dir", "/run/awid-runtime" }, { "link-missing", "/usr/local/bin/awid-deploy-api" },
        { "deploy-api-primary-group-is-awid-deploy", "primary group is 'awid-deploy', not awid-deploy-api" }, { "no-awid-deploy-api-group", "group awid-deploy-api does not exist" },
        { "runtime-in-the-deploy-api-group", "awid-runtime is in the awid-deploy-api group" }, { "runtime-primary-group-wrong", "awid-runtime's primary group is 'docker'" },
        { "data-dir-group-readable", "/var/lib/awid-deploy has mode 750" }, { "data-dir-world-readable", "/var/lib/awid-deploy has mode 755" }, { "data-dir-missing", "/var/lib/awid-deploy does not exist" },
        { "keys-dir-group-readable", "/var/lib/awid-deploy/keys has mode 750" }, { "cert-dir-open", "/var/lib/awid-deploy/cert has mode 777" },
        { "data-dir-owned-by-the-wrong-account", "owned by azureuser:awid-deploy-api" }, { "data-dir-has-the-shared-group", "owned by awid-deploy-api:awid-deploy; it must be" },
    };

    [LinuxBashTheory]
    [MemberData(nameof(HostDefects))]
    public void The_check_catches(string defect, string expected)
    {
        var env = ReadyHost();
        var denv = R("etc/awid/deploy-api.env"); var renv = R("etc/awid/runtime.env");
        string Sub(string path, string from, string to) { File.WriteAllText(path, File.ReadAllText(path).Replace(from, to)); return path; }
        switch (defect)
        {
            case "placeholder-listen-address": Sub(denv, "http://10.9.8.7:9090", "http://REPLACE-WITH-LISTEN-ADDRESS:9090"); break;
            case "wildcard-listen-address": Sub(denv, "http://10.9.8.7:9090", "http://0.0.0.0:9090"); break;
            case "ipv6-wildcard": Sub(denv, "http://10.9.8.7:9090", "http://[::]:9090"); break;
            case "core-url-trailing-slash": Sub(denv, "core.example.test", "core.example.test/"); break;
            case "core-url-http": Sub(denv, "https://core", "http://core"); break;
            case "core-secret-in-env": File.AppendAllText(denv, "Deploy__DeployCoreServiceSecret=x\n"); break;
            case "connection-string-in-env": File.AppendAllText(denv, "ConnectionStrings__AwidDeploy=Host=x\n"); break;
            case "acr-mismatch": Sub(denv, "Deploy__AcrHostname=registry.example.test", "Deploy__AcrHostname=other.example.test"); break;
            case "bad-token-hash": Sub(denv, Hex('d'), "not-a-hash"); break;
            case "env-world-readable": File.SetUnixFileMode(denv, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead); break;
            case "credential-group-readable": File.SetUnixFileMode(R("etc/awid/credentials/deploy-core-service-secret"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead); break;
            case "credential-empty": File.WriteAllText(R("etc/awid/credentials/deploy-db-connection-string"), ""); break;
            case "credential-missing": File.Delete(R("etc/awid/acr-credential")); break;
            case "quota-image-by-tag": Sub(renv, $"docker.io/library/busybox@sha256:{Hex('c')}", "docker.io/library/busybox:latest"); break;
            case "testing-mode": File.AppendAllText(renv, "Runtime__CapacityMode=TestingUnlimited\n"); break;
            case "capacity-missing": Sub(renv, "Runtime__Capacity__MaxTotalImageStorageMb=10240\n", ""); break;
            case "capacity-zero": Sub(renv, "Runtime__Capacity__MaxTenants=10", "Runtime__Capacity__MaxTenants=0"); break;
            case "bad-firewall-hash": Sub(renv, Hex('a'), "abc"); break;
            case "deploy-api-in-docker": env["FAKE_MEMBERS_awid_deploy_api"] = "awid-deploy-api awid-deploy docker"; break;
            case "runtime-not-in-docker": env["FAKE_MEMBERS_awid_runtime"] = "awid-runtime awid-deploy"; break;
            case "no-deploy-user": env["FAKE_USERS"] = "awid-runtime"; break;
            case "no-socket-dir": Directory.Delete(R("run/awid-runtime")); break;
            case "link-missing": File.Delete(R("usr/local/bin/awid-deploy-api")); break;
            case "deploy-api-primary-group-is-awid-deploy": env["FAKE_PRIMARY_awid_deploy_api"] = "awid-deploy"; break;        // how the VM was found on 2026-11-17
            case "no-awid-deploy-api-group": env["FAKE_GROUPS"] = "docker awid-deploy awid-runtime"; break;
            case "runtime-in-the-deploy-api-group": env["FAKE_MEMBERS_awid_runtime"] = "awid-runtime docker awid-deploy awid-deploy-api"; break;
            case "runtime-primary-group-wrong": env["FAKE_PRIMARY_awid_runtime"] = "docker"; break;
            case "data-dir-group-readable": File.SetUnixFileMode(R("var/lib/awid-deploy"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute); break;   // 0750: as found
            case "data-dir-world-readable": File.SetUnixFileMode(R("var/lib/awid-deploy"), (UnixFileMode)0b111_101_101); break;
            case "data-dir-missing": Directory.Delete(R("var/lib/awid-deploy"), true); break;
            case "keys-dir-group-readable": File.SetUnixFileMode(R("var/lib/awid-deploy/keys"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute); break;
            case "data-dir-owned-by-the-wrong-account": env["FAKE_DATA_OWNER"] = "azureuser"; break;
            case "data-dir-has-the-shared-group": env["FAKE_DATA_GROUP"] = "awid-deploy"; break;                              // the VM as found on 2026-11-17
            case "cert-dir-open": File.SetUnixFileMode(R("var/lib/awid-deploy/cert"), (UnixFileMode)0b111_111_111); break;
        }

        var (exit, output) = Check(env);

        Assert.Equal(1, exit);
        Assert.Contains("FAIL:", output);
        Assert.Contains(expected, output);
        Assert.DoesNotContain(Sentinel, output);
    }

    [LinuxBashFact]
    public void A_listen_address_other_than_the_decided_one_is_a_warning_naming_why_and_the_decided_one_is_not()
    {
        var env = ReadyHost();

        var other = Check(env);
        Assert.Contains("WARN: ASPNETCORE_URLS is not http://172.30.0.1:9090", other.Output);

        File.WriteAllText(R("etc/awid/deploy-api.env"), File.ReadAllText(R("etc/awid/deploy-api.env")).Replace("http://10.9.8.7:9090", "http://172.30.0.1:9090"));
        var decided = Check(env);
        Assert.Equal(0, decided.Exit);
        Assert.DoesNotContain("ASPNETCORE_URLS is not", decided.Output);
    }

    [LinuxBashFact]
    public void Testing_capacity_mode_is_only_tolerated_when_explicitly_allowed_and_then_it_is_a_warning()
    {
        var env = ReadyHost();
        File.AppendAllText(R("etc/awid/runtime.env"), "Runtime__CapacityMode=TestingUnlimited\n");

        var (exit, output) = Check(env, "--allow-testing-capacity");

        Assert.Equal(0, exit);
        Assert.Contains("WARN: Runtime__CapacityMode=TestingUnlimited", output);
    }
}
