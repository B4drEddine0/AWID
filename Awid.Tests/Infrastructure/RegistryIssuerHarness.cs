using Awid.ControlPlane.Registry;
using Awid.Gateway;
using Awid.Gateway.Registry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Infrastructure;

/// <summary>
/// The real issuer, token source and HTTP clients (built by the production registration, <see cref="RegistryIssuerServiceCollectionExtensions.AddRegistryIssuer"/>) wired to a
/// <see cref="FakeAzure"/> through <see cref="RegistryAzureEndpoints"/>, with test-sized timings and every log line captured.
/// </summary>
public sealed class RegistryIssuerHarness : IAsyncDisposable
{
    private RegistryIssuerHarness(FakeAzure azure, ServiceProvider provider, CapturingLoggerProvider logs, ManualClock clock, RegistryAzureEndpoints endpoints)
    {
        Azure = azure;
        Provider = provider;
        Logs = logs;
        Clock = clock;
        Endpoints = endpoints;
    }

    public FakeAzure Azure { get; }

    public ServiceProvider Provider { get; }

    public CapturingLoggerProvider Logs { get; }

    public ManualClock Clock { get; }

    public RegistryAzureEndpoints Endpoints { get; }

    public IRegistryIssuer Issuer => Provider.GetRequiredService<IRegistryIssuer>();

    public ImdsTokenSource Tokens => Provider.GetRequiredService<ImdsTokenSource>();

    /// <summary>
    /// Test-sized timings: nothing waits long, everything still has a bound. The PER-REQUEST timeouts are generous on purpose: a test that counts requests (2 failures, then
    /// success = exactly 3) must not depend on how fast a loaded CI machine answers on loopback. With 3 s, a full Linux run on 2 CPUs once took longer than that for one answer;
    /// the client correctly timed it out and retried, and the fake had already recorded it (4 requests instead of 3). The tests ABOUT timeouts set their own short values.
    /// </summary>
    public static RegistryAzureEndpoints TestEndpoints(Uri imds, Uri arm) => new()
    {
        ImdsBase = imds,
        ArmBase = arm,
        RequestTimeout = TimeSpan.FromSeconds(30),
        ImdsRequestTimeout = TimeSpan.FromSeconds(30),
        MaxAttempts = 3,
        ImdsAttempts = 4,
        RetryBackoff = TimeSpan.FromMilliseconds(5),
        MaxRetryDelay = TimeSpan.FromMilliseconds(200),
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollDelay = TimeSpan.FromMilliseconds(20),
        MaxPolls = 50,
        MaxResponseBytes = 64 * 1024,
    };

    public static async Task<RegistryIssuerHarness> CreateAsync(Func<RegistryAzureEndpoints, RegistryAzureEndpoints>? tune = null, Uri? armBaseOverride = null, string clientId = FakeAzure.ClientId)
    {
        var azure = await FakeAzure.StartAsync();
        var endpoints = TestEndpoints(azure.BaseUri, armBaseOverride ?? azure.BaseUri);
        if (tune is not null) endpoints = tune(endpoints);

        var logs = new CapturingLoggerProvider();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(endpoints);
        services.AddSingleton<IOptions<GatewayOptions>>(Options.Create(new GatewayOptions
        {
            Registry = new RegistryOptions
            {
                Enabled = true,
                SubscriptionId = FakeAzure.Subscription,
                ResourceGroup = FakeAzure.ResourceGroup,
                RegistryName = FakeAzure.RegistryName,
                LoginServer = "awiddeploy.azurecr.io",
                ManagedIdentityClientId = clientId,
            },
        }));
        services.AddRegistryIssuer();
        return new RegistryIssuerHarness(azure, services.BuildServiceProvider(), logs, clock, endpoints);
    }

    /// <summary>A request exactly as the credential service will build it from a database row.</summary>
    public RegistryIssueRequest NewRequest(Guid? user = null)
    {
        var id = Guid.CreateVersion7();
        var ns = (user ?? Guid.NewGuid()).ToString("D");
        return new RegistryIssueRequest(id, ns, RegistryNaming.TokenName(id), RegistryNaming.ScopeMapName(id), RegistryNaming.PasswordName, Clock.GetUtcNow().AddMinutes(30));
    }

    public async ValueTask DisposeAsync()
    {
        await Provider.DisposeAsync();
        await Azure.DisposeAsync();
    }
}
