namespace Awid.Deploy;

/// <summary>
/// The one registration of the HTTP client <see cref="CoreApiClient"/> uses to talk to the Gateway's private API. The production host and the tests both call
/// <see cref="AddCoreApiHttpClient"/>, so the behaviour the tests check is the behaviour that runs.
/// </summary>
public static class CoreApiHttpClient
{
    /// <summary>The client name <see cref="CoreApiClient"/> asks the factory for.</summary>
    public const string Name = "core-api";

    /// <summary>How long one request to the Core may take before it is abandoned.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Registers the client with a <see cref="RequestTimeout"/> and WITHOUT automatic redirects. The Core is called with the Deploy API's service token, which
    /// must never be sent anywhere a redirect points, and a redirect is not an answer to what was asked: a 3xx is returned to the caller as it is, which treats
    /// it as "not accepted" (a usage report stays unreported; no entitlement is granted).
    /// </summary>
    public static IHttpClientBuilder AddCoreApiHttpClient(this IServiceCollection services) =>
        services.AddHttpClient(Name)
            .ConfigureHttpClient(client => client.Timeout = RequestTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
}
