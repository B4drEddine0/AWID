using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awid.Cli;
using Awid.Cli.Update;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Awid.Tests.Cli;

/// <summary>
/// <c>awid update</c> against a local release server laid out like https://awid.dev/releases (latest.json, v/&lt;version&gt;/manifest.json, archives and .sha256 files): version checks,
/// platform selection, installation detection, checksum and archive verification, interrupted downloads, the safe replacement with its backup, and the rollback when the new
/// executable does not work. The "executables" here are text files that say their version; the version runner reads them instead of running them, and records every file it was asked
/// about, which proves nothing unverified is ever run.
/// </summary>
public sealed class UpdateCommandTests
{
    // ---- versions, platforms, installations ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("0.1.10", "0.1.9", 1)]
    [InlineData("1.0.0", "1.0.0-rc.2", 1)]
    [InlineData("1.0.0-rc.10", "1.0.0-rc.2", 1)]
    [InlineData("1.0.0-alpha", "1.0.0-1", 1)]
    [InlineData("0.2.0", "0.2.0", 0)]
    [InlineData("0.1.4", "0.2.0", -1)]
    public void Versions_compare_like_the_publisher_that_decides_latest(string a, string b, int expected)
    {
        Assert.True(ReleaseVersion.TryParse(a, out var va));
        Assert.True(ReleaseVersion.TryParse(b, out var vb));
        Assert.Equal(expected, va.CompareTo(vb));
        Assert.Equal(expected, Math.Sign(Awid.Release.SemVer.Parse(a).CompareTo(Awid.Release.SemVer.Parse(b))));   // the publisher's rules
    }

    [Theory]
    [InlineData("v0.2.0", true)]
    [InlineData("0.2", false)]
    [InlineData("01.2.3", false)]
    [InlineData("0.2.0+build", false)]
    [InlineData("../0.2.0", false)]
    public void Only_release_versions_are_accepted(string text, bool ok) => Assert.Equal(ok, ReleaseVersion.TryParse(text, out _));

    [Theory]
    [InlineData("windows", Architecture.X64, "win-x64", ".zip")]
    [InlineData("windows", Architecture.Arm64, "win-x64", ".zip")]
    [InlineData("linux", Architecture.X64, "linux-x64", ".tar.gz")]
    [InlineData("linux", Architecture.Arm64, "linux-arm64", ".tar.gz")]
    [InlineData("osx", Architecture.X64, "osx-x64", ".tar.gz")]
    [InlineData("osx", Architecture.Arm64, "osx-arm64", ".tar.gz")]
    public void The_build_for_each_supported_platform_is_selected(string os, Architecture arch, string rid, string extension)
    {
        var platform = os switch { "windows" => OSPlatform.Windows, "linux" => OSPlatform.Linux, _ => OSPlatform.OSX };
        var (selected, problem) = UpdatePlatform.Detect(platform, arch);
        Assert.Null(problem);
        Assert.Equal((rid, extension), (selected!.Rid, selected.ArchiveExtension));
        Assert.Equal($"awid-0.3.0-{rid}{extension}", selected.ArchiveName("0.3.0"));
        Assert.Equal(os == "osx" ? "darwin" : os, selected.Os);   // the manifest's names
    }

    [Fact]
    public void Unsupported_platforms_are_refused_with_the_reason()
    {
        Assert.Contains("X86", UpdatePlatform.Detect(OSPlatform.Windows, Architecture.X86).Problem);
        Assert.Contains("Arm", UpdatePlatform.Detect(OSPlatform.Linux, Architecture.Arm).Problem);
        Assert.Contains("operating system", UpdatePlatform.Detect(OSPlatform.FreeBSD, Architecture.X64).Problem);
    }

    [Theory]
    [InlineData(@"C:\Users\me\AppData\Local\AWID\bin\awid.exe", "", "awid.exe", InstallKind.Standalone)]
    [InlineData("/home/me/.local/bin/awid", "", "awid", InstallKind.Standalone)]
    [InlineData(@"C:\Users\me\.dotnet\tools\awid.exe", @"C:\Users\me\.dotnet\tools\.store\awid\0.2.0\awid\0.2.0\tools\net10.0\any\awid.dll", "awid.exe", InstallKind.DotnetTool)]
    [InlineData("/home/me/.dotnet/tools/awid", "/home/me/.dotnet/tools/.store/awid/0.2.0/awid/0.2.0/tools/net10.0/any/awid.dll", "awid", InstallKind.DotnetTool)]
    [InlineData("/usr/bin/dotnet", "/src/AWID/Awid.Cli/bin/Debug/net10.0/awid.dll", "awid", InstallKind.Development)]
    [InlineData("/opt/homebrew/Cellar/awid/0.2.0/bin/awid", "", "awid", InstallKind.PackageManager)]
    [InlineData("/home/linuxbrew/.linuxbrew/Cellar/awid/0.2.0/bin/awid", "", "awid", InstallKind.PackageManager)]
    [InlineData(@"C:\Users\me\AppData\Local\Microsoft\WinGet\Packages\B4drEddine0.AWID_Microsoft.Winget.Source_8wekyb3d8bbwe\awid.exe", "", "awid.exe", InstallKind.PackageManager)]
    [InlineData(@"C:\Users\me\AppData\Local\Microsoft\WinGet\Links\awid.exe", "", "awid.exe", InstallKind.PackageManager)]
    [InlineData(@"C:\Users\me\scoop\apps\awid\0.2.0\awid.exe", "", "awid.exe", InstallKind.PackageManager)]
    [InlineData("/tmp/x/some-renamed-tool", "", "awid", InstallKind.Development)]
    public void The_installation_method_is_detected_and_only_the_installers_executable_updates_itself(string processPath, string assembly, string exe, InstallKind expected)
    {
        var installation = Installation.Detect(processPath, assembly, exe);
        Assert.Equal(expected, installation.Kind);
        Assert.Equal(expected == InstallKind.Standalone, installation.CanSelfUpdate);
        if (expected == InstallKind.DotnetTool) Assert.Contains("dotnet tool update --global AWID", installation.HowToUpdate);
        if (processPath.Contains("WinGet")) Assert.EndsWith("winget upgrade B4drEddine0.AWID", installation.HowToUpdate);
        if (processPath.Contains("scoop")) Assert.EndsWith("scoop update awid", installation.HowToUpdate);
        if (processPath.Contains("Cellar/awid")) Assert.EndsWith("brew upgrade awid", installation.HowToUpdate);
    }

    [Theory]
    [InlineData("awid 0.2.0 (protocol 1)\n", "0.2.0")]
    [InlineData("awid 1.0.0-rc.1 (protocol 1)", "1.0.0-rc.1")]
    [InlineData("mytunnel 0.2.0", null)]
    [InlineData("awid garbage", null)]
    [InlineData(null, null)]
    public void The_reported_version_is_read_from_the_version_line(string? output, string? expected) => Assert.Equal(expected, Updater.ParseVersionOutput(output));

    // ---- a release server -----------------------------------------------------------------------------------------------------------------

    private static readonly UpdatePlatform Linux = UpdatePlatform.Detect(OSPlatform.Linux, Architecture.X64).Platform!;
    private static readonly UpdatePlatform Windows = UpdatePlatform.Detect(OSPlatform.Windows, Architecture.X64).Platform!;

    private static byte[] Exe(string version) => Encoding.ASCII.GetBytes($"awid {version} (protocol 1)\n");

    private static byte[] Archive(UpdatePlatform platform, params (string Name, byte[] Content)[] entries)
    {
        using var buffer = new MemoryStream();
        if (platform.ArchiveExtension == ".zip")
        {
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var (name, content) in entries)
                {
                    using var s = zip.CreateEntry(name).Open();
                    s.Write(content);
                }
        }
        else
        {
            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            using (var tar = new TarWriter(gzip))
                foreach (var (name, content) in entries)
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content), Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute });
        }
        return buffer.ToArray();
    }

    private sealed class ReleaseServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public Dictionary<string, Func<HttpContext, Task>> Files { get; } = new(StringComparer.Ordinal);
        public List<string> Requests { get; } = [];
        public Uri Base { get; }

        private ReleaseServer(WebApplication app, Uri @base) { _app = app; Base = @base; }

        public static async Task<ReleaseServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            ReleaseServer? self = null;
            app.Map("/releases/{**path}", async (HttpContext context, string path) =>
            {
                lock (self!.Requests) self.Requests.Add(path);
                if (self.Files.TryGetValue(path, out var serve)) await serve(context);
                else context.Response.StatusCode = 404;
            });
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
            self = new ReleaseServer(app, new Uri(address.TrimEnd('/') + "/releases/"));
            return self;
        }

        public void Bytes(string path, byte[] content) => Files[path] = async c => { c.Response.ContentLength = content.Length; await c.Response.Body.WriteAsync(content); };

        /// <summary>Publishes a release the way Awid.Release does: archive, .sha256, manifest; optionally as latest.</summary>
        public (string Name, string Sha256) Publish(UpdatePlatform platform, string version, byte[]? archive = null, bool latest = true, bool prerelease = false)
        {
            archive ??= Archive(platform, (platform.ExecutableName, Exe(version)));
            var name = platform.ArchiveName(version);
            var sha = Convert.ToHexStringLower(SHA256.HashData(archive));
            Bytes($"v/{version}/{name}", archive);
            Bytes($"v/{version}/{name}.sha256", Encoding.ASCII.GetBytes($"{sha}  {name}\n"));
            var manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                schema = 1, version, tag = "v" + version, prerelease,
                files = new[] { new { name, os = platform.Os, arch = platform.Arch, size = (long)archive.Length, sha256 = sha } },
            }));
            Bytes($"v/{version}/manifest.json", manifest);
            if (latest) Bytes("latest.json", manifest);
            return (name, sha);
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    /// <summary>An installed CLI in a temporary folder, and the command around it.</summary>
    private sealed class Rig : IDisposable
    {
        public string Dir { get; } = Directory.CreateTempSubdirectory("awid-update-test-").FullName;
        public string Exe { get; }
        public StringWriter Out { get; } = new();
        public StringWriter Err { get; } = new();
        public List<string> Ran { get; } = [];
        public string Everything => Out.ToString() + Err.ToString();
        /// <summary>What the INSTALLED executable reports after the swap (null: what its content says). A broken new version is simulated with this.</summary>
        public string? InstalledReports { get; set; }
        private readonly UpdatePlatform _platform;

        public Rig(UpdatePlatform platform, string installed = "0.2.0")
        {
            _platform = platform;
            Exe = Path.Combine(Dir, platform.ExecutableName);
            File.WriteAllBytes(Exe, UpdateCommandTests.Exe(installed));
        }

        public string Installed => File.ReadAllText(Exe);
        public string Backup => Updater.BackupPath(Exe);

        public Task<int> RunAsync(ReleaseServer server, Installation? installation = null, string current = "0.2.0", params string[] args)
        {
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            Task<string?> Version(string path, CancellationToken ct)
            {
                lock (Ran) Ran.Add(path);
                if (path == Exe && InstalledReports is not null) return Task.FromResult<string?>(InstalledReports);
                return Task.FromResult<string?>(File.Exists(path) ? File.ReadAllText(path) : null);
            }
            var command = new UpdateCommand(Out, Err, http, server.Base, current, installation ?? new Installation(InstallKind.Standalone, Exe, "test install"), _platform, null, Version);
            return command.RunAsync(CommandLine.Parse(args), CancellationToken.None);
        }

        public void Dispose() { try { Directory.Delete(Dir, true); } catch (IOException) { } }
    }

    // ---- update flows --------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Check_reports_an_available_update_and_writes_nothing()
    {
        await using var server = await ReleaseServer.StartAsync();
        server.Publish(Linux, "0.3.0");
        using var rig = new Rig(Linux);

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(server, args: "--check"));
        Assert.Contains("An update is available: 0.2.0 -> 0.3.0", rig.Out.ToString());
        Assert.Equal(["latest.json"], server.Requests);   // nothing downloaded
        Assert.Contains("0.2.0", rig.Installed);
        Assert.Empty(rig.Ran);
    }

    [Theory]
    [InlineData("linux")]
    [InlineData("windows")]
    public async Task An_update_installs_the_verified_release_and_keeps_the_previous_version(string os)
    {
        var platform = os == "linux" ? Linux : Windows;
        await using var server = await ReleaseServer.StartAsync();
        server.Publish(platform, "0.3.0");
        using var rig = new Rig(platform);

        var exit = await rig.RunAsync(server);

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        Assert.Contains("awid 0.3.0", rig.Installed);
        Assert.Contains("awid 0.2.0", File.ReadAllText(rig.Backup));                       // the previous version is kept
        Assert.Contains("Checksum verified (SHA-256)", rig.Out.ToString());
        Assert.Contains("awid 0.3.0 is installed", rig.Out.ToString());
        Assert.Equal([Path.GetFileName(rig.Exe), Path.GetFileName(rig.Backup)], Directory.GetFiles(rig.Dir).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());   // nothing else left behind
        Assert.DoesNotContain(Directory.GetFiles(rig.Dir), f => Path.GetFileName(f).Contains(".new-") || f.EndsWith(".failed"));   // no leftovers
        if (!OperatingSystem.IsWindows()) Assert.True(File.GetUnixFileMode(rig.Exe).HasFlag(UnixFileMode.UserExecute));
    }

    [Fact]
    public async Task Up_to_date_installs_nothing_and_a_newer_local_build_is_left_alone()
    {
        await using var server = await ReleaseServer.StartAsync();
        server.Publish(Linux, "0.2.0");
        using var rig = new Rig(Linux);
        Assert.Equal(ExitCodes.Success, await rig.RunAsync(server));
        Assert.Contains("already installed", rig.Out.ToString());

        using var newer = new Rig(Linux, "0.4.0");
        Assert.Equal(ExitCodes.Success, await newer.RunAsync(server, current: "0.4.0"));
        Assert.Contains("newer than the latest release", newer.Out.ToString());
        Assert.Equal(["latest.json", "latest.json"], server.Requests);
    }

    [Fact]
    public async Task A_specific_version_can_be_installed_also_an_older_one_and_an_unknown_one_is_refused()
    {
        await using var server = await ReleaseServer.StartAsync();
        server.Publish(Linux, "0.3.0");
        server.Publish(Linux, "0.1.4", latest: false);
        using var rig = new Rig(Linux);

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(server, args: ["--version", "0.1.4"]));
        Assert.Contains("awid 0.1.4", rig.Installed);
        Assert.Contains("older release", rig.Out.ToString());

        Assert.Equal(ExitCodes.Error, await rig.RunAsync(server, current: "0.1.4", args: ["--version", "9.9.9"]));
        Assert.Contains("There is no AWID release 9.9.9", rig.Err.ToString());
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(server, args: ["--version", "latest"]));
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(server, args: ["--check", "--version", "0.3.0"]));
    }

    // ---- verification: nothing unverified is installed or run ------------------------------------------------------------------------------------

    public static TheoryData<string> Tampering => new() { "archive", "checksum-file", "truncated", "extra-file", "wrong-name" };

    [Theory]
    [MemberData(nameof(Tampering))]
    public async Task A_release_that_does_not_verify_changes_nothing_and_is_never_run(string tampering)
    {
        await using var server = await ReleaseServer.StartAsync();
        var (name, _) = server.Publish(Linux, "0.3.0");
        var good = Archive(Linux, ("awid", Exe("0.3.0")));
        switch (tampering)
        {
            case "archive":   // the archive differs from what the manifest and the .sha256 say
                var evil = Archive(Linux, ("awid", Encoding.ASCII.GetBytes("awid 0.3.0 evil\n")));
                server.Bytes($"v/0.3.0/{name}", evil);
                break;
            case "checksum-file":   // the .sha256 disagrees with the manifest
                server.Bytes($"v/0.3.0/{name}.sha256", Encoding.ASCII.GetBytes($"{new string('0', 64)}  {name}\n"));
                break;
            case "truncated":   // the connection ends early, without a Content-Length
                server.Files[$"v/0.3.0/{name}"] = async c => await c.Response.Body.WriteAsync(good.AsMemory(0, good.Length / 2));
                break;
            case "extra-file":   // verified, but the archive holds more than the executable
                server.Publish(Linux, "0.3.0", Archive(Linux, ("awid", Exe("0.3.0")), ("evil.sh", "x"u8.ToArray())));
                break;
            case "wrong-name":
                server.Publish(Linux, "0.3.0", Archive(Linux, ("bin/awid", Exe("0.3.0"))));
                break;
        }
        using var rig = new Rig(Linux);

        Assert.Equal(ExitCodes.Error, await rig.RunAsync(server));

        Assert.Contains("awid 0.2.0", rig.Installed);   // unchanged
        Assert.False(File.Exists(rig.Backup));
        Assert.Contains("Nothing was installed", rig.Err.ToString());
        Assert.Empty(rig.Ran);                          // nothing downloaded was ever run
    }

    [Fact]
    public async Task A_verified_executable_that_reports_another_version_is_not_installed()
    {
        await using var server = await ReleaseServer.StartAsync();
        server.Publish(Linux, "0.3.0", Archive(Linux, ("awid", Exe("0.2.9"))));
        using var rig = new Rig(Linux);

        Assert.Equal(ExitCodes.Error, await rig.RunAsync(server));
        Assert.Contains("reports 0.2.9, not 0.3.0", rig.Err.ToString());
        Assert.Contains("awid 0.2.0", rig.Installed);
    }

    [Fact]
    public async Task A_prerelease_marked_latest_is_never_installed_without_a_version()
    {
        await using var server = await ReleaseServer.StartAsync();
        server.Publish(Linux, "0.3.0-rc.1", prerelease: true);
        using var rig = new Rig(Linux);
        Assert.Equal(ExitCodes.Error, await rig.RunAsync(server));
        Assert.Contains("prerelease", rig.Err.ToString());

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(server, args: ["--version", "0.3.0-rc.1"]));   // asked for by name: allowed
        Assert.Contains("awid 0.3.0-rc.1", rig.Installed);
    }

    // ---- failures and recovery ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task When_the_new_executable_does_not_work_in_place_the_previous_one_is_restored()
    {
        await using var server = await ReleaseServer.StartAsync();
        server.Publish(Linux, "0.3.0");
        using var rig = new Rig(Linux) { InstalledReports = "crash" };

        Assert.Equal(ExitCodes.Error, await rig.RunAsync(server));

        Assert.Contains("previous version was restored", rig.Err.ToString());
        Assert.Contains("awid 0.2.0", rig.Installed);
        Assert.False(File.Exists(rig.Backup));
        Assert.DoesNotContain(Directory.GetFiles(rig.Dir), f => Path.GetFileName(f).Contains(".new-") || f.EndsWith(".failed"));
    }

    [Fact]
    public async Task An_unreachable_release_source_or_a_failing_one_changes_nothing()
    {
        using var rig = new Rig(Linux);
        await using (var server = await ReleaseServer.StartAsync())
        {
            server.Files["latest.json"] = c => { c.Response.StatusCode = 503; return Task.CompletedTask; };
            Assert.Equal(ExitCodes.Error, await rig.RunAsync(server));
            Assert.Contains("answered 503", rig.Err.ToString());
        }

        await using var gone = await ReleaseServer.StartAsync();
        var address = gone.Base;
        await gone.DisposeAsync();
        var command = new UpdateCommand(rig.Out, rig.Err, new HttpClient { Timeout = TimeSpan.FromSeconds(5) }, address, "0.2.0", new Installation(InstallKind.Standalone, rig.Exe, "test"), Linux, null, (_, _) => Task.FromResult<string?>(null));
        Assert.Equal(ExitCodes.Error, await command.RunAsync(CommandLine.Parse([]), CancellationToken.None));
        Assert.Contains("could not be reached", rig.Err.ToString());
        Assert.Contains("awid 0.2.0", rig.Installed);
    }

    [Fact]
    public async Task A_second_update_of_the_same_installation_waits_its_turn_and_changes_nothing()
    {
        await using var server = await ReleaseServer.StartAsync();
        server.Publish(Linux, "0.3.0");
        using var rig = new Rig(Linux);

        using (Updater.LockFolder(rig.Exe))   // another update is running
        {
            Assert.Equal(ExitCodes.Error, await rig.RunAsync(server));
            Assert.Contains("Another 'awid update'", rig.Err.ToString());
            Assert.Contains("awid 0.2.0", rig.Installed);
        }

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(server));   // and works once it is done
        Assert.Contains("awid 0.3.0", rig.Installed);
    }

    [Fact]
    public async Task A_folder_that_cannot_be_written_is_refused_before_anything_is_downloaded()
    {
        await using var server = await ReleaseServer.StartAsync();
        server.Publish(Linux, "0.3.0");
        using var rig = new Rig(Linux);
        var missing = new Installation(InstallKind.Standalone, Path.Combine(rig.Dir, "no-such-folder", "awid"), "test");

        Assert.Equal(ExitCodes.Error, await rig.RunAsync(server, missing));
        Assert.Contains("cannot write to", rig.Err.ToString());
        Assert.Equal(["latest.json"], server.Requests);
    }

    [Fact]
    public async Task A_dotnet_tool_or_development_build_never_replaces_itself_but_can_check()
    {
        await using var server = await ReleaseServer.StartAsync();
        server.Publish(Linux, "0.3.0");
        using var rig = new Rig(Linux);
        var tool = Installation.Detect("/home/me/.dotnet/tools/awid", "/home/me/.dotnet/tools/.store/awid/0.2.0/awid/0.2.0/tools/net10.0/any/awid.dll", "awid");

        Assert.Equal(ExitCodes.Error, await rig.RunAsync(server, tool));
        Assert.Contains("dotnet tool update --global AWID", rig.Err.ToString());
        Assert.Empty(server.Requests);

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(server, tool, args: "--check"));
        Assert.Contains("An update is available", rig.Out.ToString());
        Assert.Contains("awid 0.2.0", rig.Installed);
    }

    [Fact]
    public async Task The_update_command_is_wired_into_the_cli_and_documented_in_its_help()
    {
        var output = new StringWriter();
        Assert.Equal(ExitCodes.Success, await new CliApp(output, new StringWriter(), new Awid.Cli.Configuration.CliSettings(Path.GetTempPath(), _ => null)).RunAsync(["update", "--help"], CancellationToken.None));
        Assert.Contains("awid update --check", output.ToString());
        Assert.Contains("awid update --version <version>", CliApp.HelpText);
    }
}

/// <summary>The parts of an update that depend on the operating system, with real files and real processes (no fakes).</summary>
public sealed class UpdateReplacementTests
{
    /// <summary>
    /// The swap renames the RUNNING executable (Windows forbids overwriting or deleting it, but allows renaming it; Linux and macOS allow both). Proven with a real process started
    /// from the very file that is replaced.
    /// </summary>
    [Fact]
    public async Task The_running_executable_is_replaced_by_rename_and_kept_as_the_backup()
    {
        var dir = Directory.CreateTempSubdirectory("awid-swap-").FullName;
        var (source, args) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "PING.EXE"), new[] { "-n", "30", "127.0.0.1" })
            // Not a copy of sleep: on Ubuntu 26.04 coreutils is one multi-call binary that picks its tool from its own name, so a copy named "awid" does not sleep.
            // A copy of /bin/sh (dash, bash) runs the same whatever its name.
            : ("/bin/sh", new[] { "-c", "sleep 30" });
        source = File.ResolveLinkTarget(source, returnFinalTarget: true)?.FullName ?? source;   // /bin/sh is usually a link; the copy and the size are the real file's
        var exe = Path.Combine(dir, OperatingSystem.IsWindows() ? "awid.exe" : "awid");
        var staged = Path.Combine(dir, "staged");
        File.Copy(source, exe);
        File.WriteAllText(staged, "awid 0.3.0 (protocol 1)\n");
        var start = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var running = System.Diagnostics.Process.Start(start)!;
        try
        {
            await Task.Delay(300);
            Assert.False(running.HasExited, $"setup: the stand-in executable copied from {source} did not keep running (exit code {(running.HasExited ? running.ExitCode : 0)})");
            var platform = UpdatePlatform.Detect().Platform!;
            var updater = new Updater(new HttpClient(), Updater.OfficialReleases, platform, TextWriter.Null, (path, _) => Task.FromResult<string?>(File.ReadAllText(path)));
            await updater.ReplaceAsync(exe, staged, "0.3.0", CancellationToken.None);

            Assert.False(running.HasExited);                                   // it kept running from the renamed file
            Assert.Equal("awid 0.3.0 (protocol 1)\n", File.ReadAllText(exe));
            Assert.Equal(new FileInfo(source).Length, new FileInfo(Updater.BackupPath(exe)).Length);
        }
        finally
        {
            try { running.Kill(); running.WaitForExit(5000); } catch (InvalidOperationException) { }
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The real version runner on a real executable (a script), and a real rollback when the installed one fails.</summary>
    [Awid.Tests.Deploy.LinuxBashFact]
    public async Task On_linux_the_installed_executable_is_really_run_and_a_failing_one_is_rolled_back()
    {
        var dir = Directory.CreateTempSubdirectory("awid-real-").FullName;
        try
        {
            var exe = Path.Combine(dir, "awid");
            File.WriteAllText(exe, "#!/bin/sh\necho 'awid 0.2.0 (protocol 1)'\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var good = Path.Combine(dir, "good");
            File.WriteAllText(good, "#!/bin/sh\necho 'awid 0.3.0 (protocol 1)'\n");
            var broken = Path.Combine(dir, "broken");
            File.WriteAllText(broken, "#!/bin/sh\nexit 3\n");
            var updater = new Updater(new HttpClient(), Updater.OfficialReleases, UpdatePlatform.Detect().Platform!, TextWriter.Null);   // the REAL runner

            Assert.Equal("0.2.0", await updater.VersionOfAsync(exe, CancellationToken.None));
            await updater.ReplaceAsync(exe, good, "0.3.0", CancellationToken.None);
            Assert.Equal("0.3.0", await updater.VersionOfAsync(exe, CancellationToken.None));   // the copy kept the execute permission

            var failure = await Assert.ThrowsAsync<UpdateException>(() => updater.ReplaceAsync(exe, broken, "0.4.0", CancellationToken.None));
            Assert.True(failure.NothingChanged);
            Assert.Equal("0.3.0", await updater.VersionOfAsync(exe, CancellationToken.None));   // restored
        }
        finally { Directory.Delete(dir, true); }
    }
}
