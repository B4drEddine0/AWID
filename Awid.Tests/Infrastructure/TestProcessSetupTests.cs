using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Hosting;

namespace Awid.Tests.Infrastructure;

/// <summary>
/// Guards the test-process settings in <see cref="TestProcessSetup"/>: if they stop applying, the Linux inotify failures and the Windows
/// starvation timeouts come back as random failures of unrelated tests, so this fails first and says why.
/// </summary>
public sealed class TestProcessSetupTests
{
    private static void AssertNoJsonSourceWatches(IConfigurationBuilder configuration)
    {
        var json = configuration.Sources.OfType<JsonConfigurationSource>().ToList();
        Assert.NotEmpty(json);                                                                     // appsettings.json is still added ...
        Assert.All(json, source => Assert.False(source.ReloadOnChange, $"{source.Path} would start a file watcher (one inotify instance on Linux)"));   // ... but never watched
    }

    [Fact]
    public void A_slim_web_host_builds_without_a_configuration_file_watcher() =>
        AssertNoJsonSourceWatches(WebApplication.CreateSlimBuilder().Configuration);

    [Fact]
    public void A_full_web_host_builds_without_a_configuration_file_watcher() =>
        AssertNoJsonSourceWatches(WebApplication.CreateBuilder().Configuration);

    [Fact]
    public void A_generic_host_builds_without_a_configuration_file_watcher()
    {
        var builder = Host.CreateApplicationBuilder();
        AssertNoJsonSourceWatches(builder.Configuration);
    }

    [Fact]
    public void The_thread_pool_starts_with_enough_threads_for_the_parallel_in_process_servers()
    {
        ThreadPool.GetMinThreads(out var worker, out var completionPort);
        Assert.True(worker >= TestProcessSetup.MinimumThreads, $"min worker threads {worker} < {TestProcessSetup.MinimumThreads}");
        Assert.True(completionPort >= TestProcessSetup.MinimumThreads, $"min IOCP threads {completionPort} < {TestProcessSetup.MinimumThreads}");
    }
}
