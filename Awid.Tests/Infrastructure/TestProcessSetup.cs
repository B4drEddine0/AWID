using System.Runtime.CompilerServices;

namespace Awid.Tests.Infrastructure;

/// <summary>
/// Settings for the test PROCESS, applied once before any test runs. Neither changes what a test asserts; both remove a limit of the CI machine
/// that made unrelated tests fail at random (see docs/ci-reliability.md).
/// <list type="number">
/// <item><b>No configuration file watchers.</b> Every <c>WebApplication.CreateBuilder</c>/<c>CreateSlimBuilder</c> and <c>Host.CreateDefaultBuilder</c>
/// adds <c>appsettings.json</c> with <c>reloadOnChange: true</c>, which starts a <see cref="FileSystemWatcher"/>; on Linux each one is an inotify
/// instance, and GitHub's Ubuntu runners allow 128 per user. The suite builds hundreds of short-lived hosts, so whichever test happened to build
/// the 129th failed with "The configured user limit (128) on the number of inotify instances has been reached". No AWID service reloads its
/// configuration from a file at run time and no test relies on it, so the tests turn the reload off through the documented host setting
/// <c>hostBuilder:reloadConfigOnChange</c> (environment variable <c>DOTNET_hostBuilder__reloadConfigOnChange</c>). It is set only if the
/// environment has not set it already.</item>
/// <item><b>Enough thread-pool threads from the start.</b> The suite runs dozens of in-process Kestrel servers, fake gateways and clients in
/// parallel. With the default minimum (one worker per core: 4 on a hosted runner) the pool starves under that load and grows by about one thread
/// every half second, so a fake server that does no work at all did not answer for 30 seconds and a <c>Task.Run</c> did not start for 10 seconds
/// (CapacityTests' control). A higher MINIMUM only lets the pool create threads at once instead of slowly; it does not change any timeout.</item>
/// </list>
/// </summary>
internal static class TestProcessSetup
{
    public const string ReloadConfigOnChangeVariable = "DOTNET_hostBuilder__reloadConfigOnChange";

    public static int MinimumThreads => Math.Max(64, Environment.ProcessorCount * 8);

    [ModuleInitializer]
    internal static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(ReloadConfigOnChangeVariable) is null)
            Environment.SetEnvironmentVariable(ReloadConfigOnChangeVariable, "false");

        ThreadPool.GetMinThreads(out var worker, out var completionPort);
        ThreadPool.SetMinThreads(Math.Max(worker, MinimumThreads), Math.Max(completionPort, MinimumThreads));
    }
}
