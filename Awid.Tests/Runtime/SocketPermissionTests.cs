using System.Net;
using System.Net.Sockets;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>
/// M7: least-privilege socket directory and a socket whose mode is set in-process. The directory must be 2750 (setgid; the Deploy API's
/// group can enter and connect but cannot replace the socket; nobody else gets in), the socket 0660, and the service must refuse to start
/// when either is wrong. These run against real directories, a real Unix socket and the real <see cref="SocketApi"/> hosted service.
/// </summary>
public sealed class SocketPermissionTests
{
    private const UnixFileMode Good = UnixFileMode.SetGroup | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;   // 2750

    private static string TempDir(UnixFileMode mode)
    {
        var dir = Directory.CreateTempSubdirectory("awid-sockdir-").FullName;
        File.SetUnixFileMode(dir, mode);
        return dir;
    }

    // ---- the directory ----------------------------------------------------------------------------------------------------------

    [LinuxFact]
    public void A_2750_directory_has_no_problems()
    {
        var dir = TempDir(Good);
        Assert.Empty(SocketPermissions.DirectoryProblems(dir));
    }

    [LinuxFact]
    public void A_group_writable_directory_is_refused_because_the_deploy_api_could_replace_the_socket()
    {
        var dir = TempDir(Good | UnixFileMode.GroupWrite);   // the old 2770
        var problems = SocketPermissions.DirectoryProblems(dir);
        Assert.Contains(problems, p => p.Contains("group can write"));
    }

    [Theory]
    [InlineData(UnixFileMode.OtherRead)]
    [InlineData(UnixFileMode.OtherExecute)]
    [InlineData(UnixFileMode.OtherWrite)]
    public void Any_access_for_others_is_refused(UnixFileMode other)
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = TempDir(Good | other);
        Assert.Contains(SocketPermissions.DirectoryProblems(dir), p => p.Contains("others"));
    }

    [LinuxFact]
    public void A_missing_setgid_bit_is_refused_because_the_socket_would_not_inherit_the_group()
    {
        var dir = TempDir(Good & ~UnixFileMode.SetGroup);   // 0750
        Assert.Contains(SocketPermissions.DirectoryProblems(dir), p => p.Contains("setgid"));
    }

    [LinuxFact]
    public void A_directory_the_owner_cannot_write_to_is_refused()
    {
        var dir = TempDir(Good & ~UnixFileMode.UserWrite);
        Assert.Contains(SocketPermissions.DirectoryProblems(dir), p => p.Contains("owner cannot create"));
    }

    // ---- the socket -----------------------------------------------------------------------------------------------------------------

    private static string BoundSocket(string dir)
    {
        var path = Path.Combine(dir, "x.sock");
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(path));   // leaked on purpose for the life of the test process; the directory is temporary
        return path;
    }

    [LinuxFact]
    public void The_socket_mode_is_set_in_process_to_0660_and_read_back()
    {
        var path = BoundSocket(TempDir(Good));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);   // as an unlucky umask would leave it

        SocketPermissions.ApplySocketMode(path);

        Assert.Equal(SocketPermissions.SocketMode, File.GetUnixFileMode(path) & (UnixFileMode)0x1FF);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite, SocketPermissions.SocketMode);
    }

    [LinuxFact]
    public void Setting_the_mode_of_a_socket_that_does_not_exist_throws_instead_of_being_ignored()
    {
        var missing = Path.Combine(TempDir(Good), "gone.sock");
        Assert.ThrowsAny<IOException>(() => SocketPermissions.ApplySocketMode(missing));
    }

    // ---- the service refuses to start -------------------------------------------------------------------------------------------------

    private static SocketApi ApiFor(string socketPath, Rig rig) =>
        new(rig.Deployments, rig.Containers, rig.Registry, rig.Inventory, rig.Diagnostics, rig.Builds, rig.Gate,
            Options.Create(new RuntimeOptions { RuntimeSocketPath = socketPath }), NullLogger<SocketApi>.Instance);

    /// <summary>Starts the hosted service and returns the exception that stops it. Depending on the host version a startup failure surfaces
    /// from StartAsync or from ExecuteTask; either is "the service refused to start".</summary>
    private static async Task<InvalidOperationException> StartExpectingFailureAsync(SocketApi api)
    {
        try
        {
            await api.StartAsync(default);
            return await Assert.ThrowsAsync<InvalidOperationException>(() => api.ExecuteTask ?? throw new InvalidOperationException("no execute task"));
        }
        catch (InvalidOperationException ex) { return ex; }
    }

    [LinuxFact]
    public async Task The_service_refuses_to_start_when_the_socket_directory_is_unsafe()
    {
        var dir = TempDir(Good | UnixFileMode.GroupWrite);
        var api = ApiFor(Path.Combine(dir, "awid-runtime.sock"), new Rig());

        var ex = await StartExpectingFailureAsync(api);

        Assert.Contains("unsafe permissions", ex.Message);
        Assert.False(File.Exists(Path.Combine(dir, "awid-runtime.sock")));   // it never created a socket there
    }

    [LinuxFact]
    public async Task The_service_refuses_to_start_when_the_socket_directory_does_not_exist()
    {
        var api = ApiFor(Path.Combine(Path.GetTempPath(), "awid-does-not-exist-" + Guid.NewGuid().ToString("N"), "s.sock"), new Rig());
        var ex = await StartExpectingFailureAsync(api);
        Assert.Contains("systemd-tmpfiles", ex.Message);
    }

    [LinuxFact]
    public async Task In_a_safe_directory_the_real_service_serves_a_0660_socket_and_answers_over_it()
    {
        var dir = TempDir(Good);
        var path = Path.Combine(dir, "awid-runtime.sock");
        var rig = new Rig();
        var api = ApiFor(path, rig);

        await api.StartAsync(default);
        try
        {
            for (var i = 0; i < 100 && !File.Exists(path); i++) await Task.Delay(20);
            for (var i = 0; i < 100 && (File.GetUnixFileMode(path) & (UnixFileMode)0x1FF) != SocketPermissions.SocketMode; i++) await Task.Delay(20);
            Assert.Equal(SocketPermissions.SocketMode, File.GetUnixFileMode(path) & (UnixFileMode)0x1FF);

            using var client = new HttpClient(new SocketsHttpHandler
            {
                ConnectCallback = async (_, ct) =>
                {
                    var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await s.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
                    return new NetworkStream(s, ownsSocket: true);
                },
            }) { BaseAddress = new Uri("http://runtime/"), Timeout = TimeSpan.FromSeconds(10) };
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        }
        finally { using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10)); try { await api.StopAsync(stop.Token); } catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException) { /* a service that failed to start has nothing to stop */ } }
    }

    [Fact]
    public void The_service_sets_permissions_in_process_and_never_through_a_subprocess()
    {
        var code = string.Join('\n', File.ReadAllLines(RepoFile("Awid.Runtime/SocketApi.cs")).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Assert.DoesNotContain("Process.Start", code);
        Assert.DoesNotContain("\"chmod\"", code);
        Assert.Contains("SocketPermissions.ApplySocketMode", code);
        Assert.Contains("SocketPermissions.DirectoryProblems", code);
    }

    private static string RepoFile(string relative, [System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative));
}
