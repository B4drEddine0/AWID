using Awid.Deploy;
using Awid.Deploy.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Deploy;

/// <summary>
/// The real <see cref="UsageReporter"/> and the real <see cref="CoreApiClient"/> (over real HTTP to <c>coreUrl</c>) on top of the in-memory deployment repository.
/// Nothing is replaced between the reporter and the wire, so what a test sees is what the Core would receive.
/// </summary>
internal sealed class UsageRig : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    /// <param name="requestTimeout">Overrides the HTTP client's request timeout (a test that needs a request to time out must not wait 30 seconds).</param>
    public UsageRig(string coreUrl, string coreSecret, TimeSpan? requestTimeout = null)
    {
        Options = new DeployOptions { CoreUrl = coreUrl, DeployCoreServiceSecret = coreSecret };
        var services = new ServiceCollection();
        services.AddSingleton<IDeploymentRepository>(Repo);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(Options));
        var coreApi = services.AddCoreApiHttpClient();   // the production registration: 30-second timeout, no automatic redirects
        if (requestTimeout is { } timeout)
            coreApi.ConfigureHttpClient(c => c.Timeout = timeout);
        services.AddScoped<CoreApiClient>();
        _services = services.BuildServiceProvider();
        Reporter = new UsageReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<UsageReporter>.Instance);
    }

    public FakeDeploymentRepository Repo { get; } = new();

    public DeployOptions Options { get; }

    public UsageReporter Reporter { get; }

    /// <summary>An active deployment created <paramref name="age"/> ago that has not been reported yet.</summary>
    public Deployment Seed(string id, Guid owner, string name, TimeSpan age)
    {
        var deployment = DeployTestData.Row(id, user: owner, createdAt: DateTimeOffset.UtcNow - age);
        deployment.Name = name;
        Repo.Seed(deployment);
        return deployment;
    }

    public Task ReportAsync() => Reporter.ReportAsync(CancellationToken.None);

    public Task ReportAsync(CancellationToken ct) => Reporter.ReportAsync(ct);

    /// <summary>Runs <paramref name="use"/> with the real Core API client, as the Deploy API's request and background services get it (per scope).</summary>
    public async Task WithClientAsync(Func<CoreApiClient, Task> use)
    {
        await using var scope = _services.CreateAsyncScope();
        await use(scope.ServiceProvider.GetRequiredService<CoreApiClient>());
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();
}
