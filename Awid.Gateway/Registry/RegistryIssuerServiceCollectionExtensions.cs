using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Awid.Gateway.Registry;

public static class RegistryIssuerServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Azure side of the registry feature. Registering is free while the feature is off: every service is a lazily created singleton, nothing connects
    /// anywhere, and nothing reads the managed identity until <c>Gateway:Registry:Enabled</c> lets a request reach the issuer.
    /// Tests replace <see cref="RegistryAzureEndpoints"/> (never configuration) to point the issuer at a local fake.
    /// </summary>
    public static IServiceCollection AddRegistryIssuer(this IServiceCollection services)
    {
        services.TryAddSingleton(new RegistryAzureEndpoints());

        // IMDS is link-local: no proxy, no redirects. The token it returns must never be sent anywhere a redirect could lead.
        services.AddHttpClient(ImdsTokenSource.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
            .SetHandlerLifetime(TimeSpan.FromMinutes(10))
            .ConfigureHttpClient((sp, client) =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;   // every call carries its own timeout and the caller's cancellation
                client.MaxResponseContentBufferSize = sp.GetRequiredService<RegistryAzureEndpoints>().MaxResponseBytes;
            });

        // ARM carries the bearer token on every request: a redirect would hand it to whatever the redirect names.
        services.AddHttpClient(AcrRegistryIssuer.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .SetHandlerLifetime(TimeSpan.FromMinutes(10))
            .ConfigureHttpClient((sp, client) =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.MaxResponseContentBufferSize = sp.GetRequiredService<RegistryAzureEndpoints>().MaxResponseBytes;
            });

        // The public registry host forwards what Docker sends. It follows no redirect by itself: a token must not travel with one (RegistryProxyMiddleware decides).
        services.AddHttpClient(RegistryProxyMiddleware.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15) })
            .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)   // a layer takes as long as it takes; the client's connection ends it
            .RemoveAllLoggers();   // its log lines would carry the registry's address and upload state

        services.TryAddSingleton<ImdsTokenSource>();
        services.TryAddSingleton<IRegistryIssuer, AcrRegistryIssuer>();
        services.AddMetrics();   // IMeterFactory (already present in a hosted Gateway; makes the registry self-sufficient in tests)
        services.TryAddSingleton<RegistryJanitorState>();
        services.TryAddSingleton<RegistryMetrics>();
        services.TryAddSingleton<RegistryJanitorSignal>();
        services.TryAddScoped<RegistryCredentialService>();
        return services;
    }
}
