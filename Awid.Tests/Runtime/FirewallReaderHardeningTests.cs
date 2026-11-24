using System.Text.Json;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>L1: the status reader's trust boundary - symlinks, writable directories, JSON nulls.</summary>
public sealed class FirewallReaderHardeningTests
{
    private static readonly string V4 = new('1', 64);
    private static readonly string V6 = new('2', 64);
    private const string Boot = "3c0d7a9e-0000-4000-8000-000000000001";
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 15, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }

    private static string Good() => JsonSerializer.Serialize(new FirewallStatus
    {
        Schema = 1, Ok = true, GeneratedAt = Now.AddSeconds(-10), BootId = Boot, V4FileSha256 = V4, V6FileSha256 = V6,
        V4ChainSha256 = new string('a', 64), V6ChainSha256 = new string('b', 64), HostInput = true, XtPhysdev = "loaded", BrNetfilter = "loaded", Failures = [],
    });

    private static (FirewallVerifier Verifier, string Dir, string Status) Create()
    {
        var dir = Directory.CreateTempSubdirectory("awid-fwr-").FullName;
        File.WriteAllText(Path.Combine(dir, "boot_id"), Boot);
        var status = Path.Combine(dir, "status.json");
        var options = new RuntimeOptions { FirewallStatusFile = status, BootIdPath = Path.Combine(dir, "boot_id"), FirewallExpectedV4Sha256 = V4, FirewallExpectedV6Sha256 = V6 };
        return (new FirewallVerifier(Options.Create(options), NullLogger<FirewallVerifier>.Instance, new Clock(Now)), dir, status);
    }

    [Fact]
    public async Task A_normal_status_file_in_a_private_directory_is_accepted()
    {
        var (verifier, _, status) = Create();
        File.WriteAllText(status, Good());
        Assert.True((await verifier.CheckAsync(default)).Ok);
    }

    [LinuxFact]
    public async Task A_symbolic_link_in_place_of_the_status_file_is_refused_even_when_its_target_is_perfect()
    {
        var (verifier, dir, status) = Create();
        var target = Path.Combine(dir, "elsewhere.json");
        File.WriteAllText(target, Good());
        File.CreateSymbolicLink(status, target);

        var result = await verifier.CheckAsync(default);

        Assert.False(result.Ok);
        Assert.Contains("symbolic link", result.Reason);
    }

    [LinuxFact]
    public async Task A_status_directory_that_group_or_others_can_write_is_not_trusted()
    {
        var (verifier, dir, status) = Create();
        File.WriteAllText(status, Good());
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);   // 0750: fine
        Assert.True((await verifier.CheckAsync(default)).Ok);

        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);   // o+w
        var result = await verifier.CheckAsync(default);
        Assert.False(result.Ok);
        Assert.Contains("directory", result.Reason);

        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite);   // g+w
        Assert.False((await verifier.CheckAsync(default)).Ok);
    }

    [LinuxFact]
    public async Task The_file_mode_is_judged_on_the_open_handle_and_a_writable_file_is_refused()
    {
        var (verifier, _, status) = Create();
        File.WriteAllText(status, Good());
        File.SetUnixFileMode(status, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
        Assert.False((await verifier.CheckAsync(default)).Ok);
    }

    [Theory]
    [InlineData("""{"schema":1,"ok":false,"failures":null}""")]
    [InlineData("""{"schema":1,"ok":true,"generatedAt":"2026-11-16T14:59:50Z","bootId":null}""")]
    [InlineData("""{"schema":1,"ok":true,"generatedAt":"2026-11-16T14:59:50Z","bootId":"3c0d7a9e-0000-4000-8000-000000000001","v4FileSha256":null,"v6FileSha256":null}""")]
    [InlineData("""{"schema":1,"ok":true,"generatedAt":"2026-11-16T14:59:50Z","bootId":"3c0d7a9e-0000-4000-8000-000000000001","v4FileSha256":"1111111111111111111111111111111111111111111111111111111111111111","v6FileSha256":"2222222222222222222222222222222222222222222222222222222222222222","v4ChainSha256":null,"v6ChainSha256":null,"hostInput":true,"xtPhysdev":null}""")]
    public void JSON_nulls_are_a_clean_failure_never_an_exception(string json)
    {
        var result = FirewallStatusEvaluator.Evaluate(json, Now, Boot, new FirewallExpectations(V4, V6, TimeSpan.FromSeconds(90)));
        Assert.False(result.Ok);
        Assert.False(string.IsNullOrEmpty(result.Reason));
    }

    [Fact]
    public async Task A_directory_in_place_of_the_status_file_or_an_unreadable_one_is_a_failure_not_a_crash()
    {
        var (verifier, _, status) = Create();
        Directory.CreateDirectory(status);
        var result = await verifier.CheckAsync(default);
        Assert.False(result.Ok);
    }
}
